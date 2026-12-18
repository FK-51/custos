using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>よく使う指定（画面では、コマンドのボタンの隣に並べる）。</summary>
public sealed record CommandPreset(string Label, IReadOnlyList<string> Args);

/// <summary>コマンドの一覧の1件（画面のボタン1つ = custos のコマンド1つ）。</summary>
public sealed record CatalogEntry(string Name, string Usage, string Description, string Group, bool NeedsArguments, bool Server, IReadOnlyList<CommandPreset> Presets);

/// <summary>
/// custos commands [--json]：コマンドの一覧。--json は、ほかの道具（例：yall の ADE の「検証」）が custos のコマンドをボタンにするための形。
/// 群（段階）、使い方、引数が要るか、待ち受け続けるか（画面から回すものではない）、よく使う指定を返す。
/// 一覧の正本は <see cref="CommandTable"/>。ここは群とよく使う指定を足すだけ。
/// </summary>
public static class CommandCatalog
{
    /// <summary>群の並び。</summary>
    public static readonly IReadOnlyList<string> Groups =
    [
        "準備", "段階0：土台", "テスト用API", "段階1：機械判定", "段階2：再現性", "段階3：AI の探索と修正", "段階4：校正と統計", "段階5：性能",
        "結果と登録簿", "繋ぎ込み", "アダプタの適合キット", "そのほか",
    ];

    private static readonly Dictionary<string, string> GroupOf = Build(
        ("準備", ["config check", "config show", "config diff", "instructions init", "template init", "init", "next"]),
        ("段階0：土台", ["up", "down", "status", "snapshot save", "snapshot list", "reset", "settle", "state get", "state dump", "record show", "record facts", "logs", "call", "scenario run", "conformance"]),
        ("テスト用API", ["testapi check"]),
        ("段階1：機械判定", ["judge", "fuzz", "probe phases", "probe authority", "probe secrets", "bot play", "stage1"]),
        ("段階2：再現性", ["replay", "determinism", "probe time", "probe disruption"]),
        ("段階3：AI の探索と修正", ["ledger build", "explore", "loop", "fix", "hidden run", "keys init", "intake check"]),
        ("段階4：校正と統計", ["seeds check", "seeds author", "verifier measure", "calibrate", "canary", "sample", "sample resolve", "maturity", "release"]),
        ("段階5：性能", ["perf run", "perf compare", "perf capacity"]),
        ("結果と登録簿", ["results list", "results verify", "results close", "bug add", "bug update", "bug export", "commit", "dashboard", "commands"]),
        ("繋ぎ込み", ["observe", "draft", "draft list", "draft show", "draft accept", "draft reject", "config-author plumbing", "config-author spec", "reference check", "selftest"]),
        ("アダプタの適合キット", ["adapter verify", "adapter mutants", "adapter coverage", "adapter roles", "adapter sandbox-check", "adapter author", "adapter accept"]));

    private static readonly Dictionary<string, CommandPreset[]> PresetsOf = new(StringComparer.Ordinal)
    {
        ["up"] = [new("テスト用ビルド", ["--build", "test"]), new("出口のプロキシつき", ["--egress"])],
        ["conformance"] = [new("段階0", ["--stage", "0"]), new("テスト用API の項目", ["--item", "A-1,A-5,B-2,B-3,D-3,E-5"]), new("わざと壊す確認", ["--all-breakage"])],
        ["determinism"] = [new("3回", ["--runs", "3"])],
        ["explore"] = [new("代役", ["--agent", "scripted"]), new("agents.yaml の割り当て", ["--agent", "config"])],
        ["loop"] = [new("代役で1回", ["--iterations", "1", "--agent", "scripted"]), new("agents.yaml の割り当てで1回", ["--iterations", "1", "--agent", "config"])],
        ["instructions init"] = [new("アダプタの節つき", ["--with", "adapter"])],
        ["bot play"] = [new("3局", ["--games", "3"])],
        ["perf run"] = [new("mini-1 で3回", ["--profile", "mini-1", "--runs", "3"])],
        ["adapter verify"] = [],
    };

    /// <summary>一覧を作る。</summary>
    public static IReadOnlyList<CatalogEntry> Entries(IReadOnlyList<CommandSpec> commands)
    {
        ArgumentNullException.ThrowIfNull(commands);
        return commands
            .Select(c => new CatalogEntry(
                c.Name,
                c.Usage,
                c.Description,
                GroupOf.TryGetValue(c.Name, out var group) ? group : "そのほか",
                NeedsArguments(c.Name, c.Usage),
                c.Name == "dashboard",
                PresetsOf.TryGetValue(c.Name, out var presets) ? presets : []))
            .OrderBy(e => Order(e.Group))
            .ToList();
    }

    /// <summary>使い方のうち、[ ] の外に引数（&lt;…&gt; か、値の決まった選択）が残っていれば、引数が要る。</summary>
    public static bool NeedsArguments(string name, string usage)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(usage);
        var rest = usage.StartsWith(name, StringComparison.Ordinal) ? usage[name.Length..] : usage;
        var outside = new StringBuilder();
        var depth = 0;
        foreach (var ch in rest)
        {
            if (ch == '[')
            {
                depth++;
            }
            else if (ch == ']')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                outside.Append(ch);
            }
        }

        // 「[--break <壊し方>]...」の ... は繰り返しの印で、引数ではない
        return outside.ToString().Replace("...", string.Empty, StringComparison.Ordinal).Trim().Length > 0;
    }

    /// <summary>custos commands [--json]。</summary>
    public static Task<int> RunAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var entries = Entries(CommandTable.Build());
        if (args.Flag("json"))
        {
            var list = new JsonArray();
            foreach (var e in entries)
            {
                list.Add(new JsonObject
                {
                    ["name"] = e.Name,
                    ["usage"] = e.Usage,
                    ["description"] = e.Description,
                    ["group"] = e.Group,
                    ["needs_arguments"] = e.NeedsArguments,
                    ["server"] = e.Server,
                    ["presets"] = new JsonArray(e.Presets.Select(p => (JsonNode?)new JsonObject
                    {
                        ["label"] = p.Label,
                        ["args"] = new JsonArray(p.Args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
                    }).ToArray()),
                });
            }

            CliContext.OutJson(new JsonObject
            {
                ["framework_version"] = FrameworkInfo.Version,
                ["groups"] = new JsonArray(Groups.Select(g => (JsonNode?)JsonValue.Create(g)).ToArray()),
                ["commands"] = list,
            });
            return Task.FromResult(0);
        }

        foreach (var group in entries.GroupBy(e => e.Group))
        {
            CliContext.Out($"■ {group.Key}");
            foreach (var e in group)
            {
                CliContext.Out($"  custos {e.Usage}");
            }
        }

        return Task.FromResult(0);
    }

    private static int Order(string group)
    {
        for (var i = 0; i < Groups.Count; i++)
        {
            if (Groups[i] == group)
            {
                return i;
            }
        }

        return Groups.Count;
    }

    private static Dictionary<string, string> Build(params (string Group, string[] Names)[] groups)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (group, names) in groups)
        {
            foreach (var name in names)
            {
                map[name] = group;
            }
        }

        return map;
    }
}
