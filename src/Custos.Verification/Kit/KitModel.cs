using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Facts;
using Custos.Core.Scenarios;
using Custos.Core.Util;

namespace Custos.Verification.Kit;

/// <summary>題材の穴（kit.yaml の holes）。Judge と Rule は穴を見つけるべき判定器と規則、Probe はそれを動かす検査、Needs は頼るドライバの能力。</summary>
public sealed record KitHole(string Id, string Description, string Judge, string Rule, string Probe, IReadOnlyList<string> Needs);

/// <summary>
/// 適合キットの題材（kit/visible/&lt;driver&gt;/&lt;name&gt;/kit.yaml、隠しの題材は &lt;kit-hidden-repo&gt;/&lt;driver&gt;/&lt;name&gt;/kit.yaml）。
/// </summary>
public sealed record KitSubject(
    string Name,
    string Driver,
    string Dir,
    string AppDir,
    string VerifyDir,
    int ControlPort,
    IReadOnlyList<string> Observe,
    string ProbeEvent,
    IReadOnlyList<KitHole> Holes,
    IReadOnlyList<string> RandomSources,
    IReadOnlyList<string> NondeterministicPaths,
    bool Hidden,
    string StartScenario = "two-players-start.yaml",
    IReadOnlyList<string>? BotUsers = null,
    string SeedSource = "deck")
{
    /// <summary>ボットに打たせる利用者（StartScenario がつないだ利用者）。</summary>
    public IReadOnlyList<string> Players => BotUsers ?? ["alice", "bob"];

    /// <summary>題材の版（題材のディレクトリのファイルのハッシュ）。</summary>
    public string Version => KitHashes.Directory(Dir);

    /// <summary>kit.yaml を読む。</summary>
    public static KitSubject Load(string dir, bool hidden)
    {
        var path = Path.Combine(dir, "kit.yaml");
        if (!File.Exists(path))
        {
            throw new CustosException($"題材の kit.yaml がありません：{path}");
        }

        var errors = new ConfigErrors();
        var node = Scenario.ToJson(YamlDocument.Wrap(ConfigDefaults.Load(File.ReadAllText(path), "kit.yaml"), "kit.yaml", errors)) as JsonObject
            ?? throw new CustosException("kit.yaml はオブジェクトにしてください：" + path);
        if (errors.Any)
        {
            throw new CustosException("kit.yaml を読めません：" + string.Join("; ", errors.Items));
        }

        static IReadOnlyList<string> Strings(JsonNode? list) => (list as JsonArray ?? []).Select(n => n?.ToString() ?? string.Empty).Where(s => s.Length > 0).ToList();
        var holes = (node["holes"] as JsonArray ?? []).OfType<JsonObject>().Select(h => new KitHole(
            h["id"]?.ToString() ?? string.Empty,
            h["description"]?.ToString() ?? string.Empty,
            h["judge"]?.ToString() ?? string.Empty,
            h["rule"]?.ToString() ?? string.Empty,
            h["probe"]?.ToString() ?? string.Empty,
            Strings(h["needs"]))).ToList();
        var nondeterministic = node["nondeterministic"] as JsonObject ?? [];
        var control = node["control"] as JsonObject ?? [];
        return new KitSubject(
            node["name"]?.ToString() ?? Path.GetFileName(dir),
            node["driver"]?.ToString() ?? string.Empty,
            dir,
            Path.Combine(dir, node["app"]?.ToString() ?? "app"),
            Path.Combine(dir, node["verify"]?.ToString() ?? "verify"),
            int.TryParse(node["control_port"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 3998,
            Strings(node["observe"]),
            node["probe_event"]?.ToString() ?? "kitEcho",
            holes,
            Strings(nondeterministic["random_sources"]),
            Strings(nondeterministic["paths"]),
            hidden,
            control["start"]?.ToString() ?? "two-players-start.yaml",
            control["bot_users"] is JsonArray users ? Strings(users) : null,
            control["seed_source"]?.ToString() ?? "deck");
    }

    /// <summary>根（kit/visible か、隠しのリポジトリ）の下の、ドライバの題材をすべて読む。</summary>
    public static IReadOnlyList<KitSubject> Discover(string root, string driver, bool hidden)
    {
        var dir = Path.Combine(root, driver);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        return Directory.GetDirectories(dir).Order(StringComparer.Ordinal)
            .Where(d => File.Exists(Path.Combine(d, "kit.yaml")))
            .Select(d => Load(d, hidden))
            .ToList();
    }

    /// <summary>
    /// 題材の版（穴なし、または穴入り）のアプリのリポジトリを target に作る：アプリを写し、穴の差分を当て、git の履歴を1つ作る（基盤がイメージを作るのに使う）。
    /// </summary>
    public async Task<string> PrepareAppAsync(string? hole, string target, CancellationToken cancellationToken)
    {
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        CopyDirectory(AppDir, target);
        if (hole != null)
        {
            var patch = Path.Combine(Dir, "holes", hole + ".patch");
            var applied = await ProcessRunner.RunAsync("patch", ["-p1", "-s", "-i", patch], null, target, null, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            applied.EnsureSuccess($"穴 {hole} の差分を当てる");
        }

        (await ProcessRunner.RunAsync("git", ["-C", target, "init", "-q"], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("題材の git init");
        (await ProcessRunner.RunAsync("git", ["-C", target, "add", "-A"], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("題材の git add");
        (await ProcessRunner.RunAsync("git", ["-C", target, "-c", "user.name=custos-kit", "-c", "user.email=kit@localhost", "commit", "-q", "-m", hole == null ? "subject" : "subject with " + hole], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("題材の git commit");
        return target;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Contains("node_modules", StringComparer.Ordinal))
            {
                continue;
            }

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? destination);
            File.Copy(file, target, overwrite: true);
        }
    }
}

/// <summary>真実の記録の1件（kit/spec/truth-log.md）。</summary>
public sealed record TruthEvent(long Seq, long T, string Kind, JsonObject Data)
{
    /// <summary>接続の識別子（conn）。</summary>
    public string? Conn => Data["conn"]?.ToString();

    /// <summary>名前（name）。</summary>
    public string? Name => Data["name"]?.ToString();

    /// <summary>中身（payload）。</summary>
    public JsonNode? Payload => Data["payload"];
}

/// <summary>真実の記録を読む。</summary>
public static class TruthLog
{
    /// <summary>ファイルの、通し番号が since より後の件（書きかけの行は読まない）。</summary>
    public static IReadOnlyList<TruthEvent> Read(string path, long since = 0)
    {
        var list = new List<TruthEvent>();
        if (!File.Exists(path))
        {
            return list;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            JsonObject? node;
            try
            {
                node = JsonNode.Parse(line) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }

            if (node == null)
            {
                continue;
            }

            var seq = node["seq"]?.GetValue<long>() ?? 0;
            if (seq <= since)
            {
                continue;
            }

            list.Add(new TruthEvent(seq, node["t"]?.GetValue<long>() ?? 0, node["kind"]?.ToString() ?? string.Empty, node));
        }

        return list;
    }

    /// <summary>最後の通し番号（なければ 0）。</summary>
    public static long LastSeq(string path) => Read(path).Select(e => e.Seq).DefaultIfEmpty(0).Max();
}

/// <summary>検査1つの結果。</summary>
public sealed record KitCheckResult(string Check, string Subject, string Variant, string Outcome, string Summary, IReadOnlyList<string> Problems, JsonNode? Details)
{
    /// <summary>合格。</summary>
    public const string Passed = "pass";

    /// <summary>不合格。</summary>
    public const string Failed = "fail";

    /// <summary>対象外（宣言していない能力など。理由を Summary に書く）。</summary>
    public const string Skipped = "skip";

    /// <summary>JSON にする。</summary>
    public JsonObject ToJson() => new()
    {
        ["check"] = Check,
        ["subject"] = Subject,
        ["variant"] = Variant,
        ["outcome"] = Outcome,
        ["summary"] = Summary,
        ["problems"] = new JsonArray(Problems.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
        ["details"] = Details?.DeepClone(),
    };
}

/// <summary>ハッシュの補助（キット、題材、ドライバの版）。</summary>
public static class KitHashes
{
    /// <summary>ディレクトリの中のファイル（node_modules と bin、obj を除く）の、相対パスと中身のハッシュ。</summary>
    public static string Directory(string dir)
    {
        if (!System.IO.Directory.Exists(dir))
        {
            return "missing";
        }

        var lines = System.IO.Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))
            .Where(r => !r.Split('/').Any(p => p is "node_modules" or "bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .Select(r => r + " " + Hashing.Sha256Hex(File.ReadAllBytes(Path.Combine(dir, r))));
        return Hashing.Sha256Hex(string.Join("\n", lines))[..16];
    }
}

/// <summary>キットが使う、事実の補助。</summary>
public static class KitFacts
{
    /// <summary>接続から、アプリが付けた識別子と利用者（最後に開いたときのもの）。</summary>
    public static Dictionary<string, (string AppId, string? User)> Connections(IEnumerable<Fact> facts)
    {
        var map = new Dictionary<string, (string AppId, string? User)>(StringComparer.Ordinal);
        foreach (var opened in facts.OfType<ConnectionFact>().Where(c => c.Event == ConnectionEvent.Opened && c.AppId != null))
        {
            map[opened.Connection] = (opened.AppId ?? string.Empty, opened.User);
        }

        return map;
    }
}
