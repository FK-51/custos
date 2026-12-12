using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;

namespace Custos.Core.Onboarding;

/// <summary>次に書く宣言の1行（custos next）。</summary>
public sealed record NextDeclaration(int Order, string What, string File, string Example, int Resolves, string Evidence);

/// <summary>
/// 次に書くもの（設計書 第24.11節、作業指示書 タスク9）。最新の結果（pending-declarations.json）と drafts/index.yaml から、
/// 設計書の順で示す：1. 資格情報の候補とその可視性 2. 宣言待ちの多い路と入力 3. 下書きにある未処理の項目
/// 4. 観測したが局面の宣言がない入力 5. 重大度の高い種類に関わるのに、不変条件がない状態。
/// </summary>
public static class NextDeclarations
{
    /// <summary>計算する。</summary>
    public static IReadOnlyList<NextDeclaration> Compute(ConfigSet config, string verifyRepo, string resultsDir)
    {
        ArgumentNullException.ThrowIfNull(config);
        var rows = new List<NextDeclaration>();
        var (pending, run) = LatestPending(resultsDir);
        var drafts = DraftIndex.Load(verifyRepo);
        string? DraftFor(string declaration) =>
            drafts.Items.FirstOrDefault(i => i.Status == DraftStatus.Pending && Matches(i, declaration))?.Id;

        // 1. 資格情報の候補（なりすましに直結する）
        foreach (var (declaration, count) in pending.Where(p => p.Declaration.StartsWith("security ", StringComparison.Ordinal) || (p.Declaration.StartsWith("visibility ", StringComparison.Ordinal) && MessageAnalysis.CredentialLikeName(p.Declaration))))
        {
            var target = declaration[(declaration.IndexOf(' ', StringComparison.Ordinal) + 1)..];
            var draft = DraftFor(declaration);
            rows.Add(new NextDeclaration(1, $"資格情報の候補 {target} を秘密の値として宣言し、本人だけが見てよいとする{(draft != null ? $"（下書き {draft}）" : string.Empty)}",
                declaration.StartsWith("security ", StringComparison.Ordinal) ? "security.yaml" : "authority.yaml",
                draft != null ? $"custos draft accept {draft}" : declaration.StartsWith("security ", StringComparison.Ordinal) ? $"flags: {{ state_keys: [{KeyHint(config, target)}] }}" : $"state: {{ {target}: {{ visibility: owner }} }}",
                count, $"results/runs/{run}/pending-declarations.json"));
        }

        // 2. 宣言待ちの多い路と入力
        foreach (var (declaration, count) in pending.Where(p => !rows.Any(r => r.Order == 1 && p.Declaration.EndsWith(r.What.Split(' ')[1], StringComparison.Ordinal))).OrderByDescending(p => p.Count))
        {
            if (rows.Any(r => r.Evidence.Contains(declaration, StringComparison.Ordinal)))
            {
                continue;
            }

            var (file, example) = declaration.Split(' ', 2) switch
            {
                ["visibility", var key] => ("authority.yaml", $"state: {{ {key.Split(' ').Last()}: {{ visibility: owner|members|all }} }}"),
                ["sent", var name] => ("authority.yaml", $"sent: {{ {name}: {{ paths: [\"$.…\"] }} }}"),
                ["security", var name] => ("security.yaml", $"flags: {{ state_keys: [{name}] }}"),
                _ => ("authority.yaml", declaration),
            };
            var draft = DraftFor(declaration);
            rows.Add(new NextDeclaration(2, $"{declaration} を宣言する{(draft != null ? $"（下書き {draft}）" : string.Empty)}", file, draft != null ? $"custos draft accept {draft}" : example, count, $"results/runs/{run}/pending-declarations.json（{declaration}）"));
        }

        // 3. 下書きにあるが、まだ取り込んでいない項目（人間が決めるものを先に）
        foreach (var item in drafts.Items.Where(i => i.Status is DraftStatus.Decide or DraftStatus.Pending).OrderBy(i => i.Status == DraftStatus.Decide ? 0 : 1).ThenBy(i => i.Direction))
        {
            if (rows.Any(r => r.What.Contains(item.Id, StringComparison.Ordinal)))
            {
                continue;
            }

            rows.Add(new NextDeclaration(3, $"下書き {item.Id}：{item.Summary}", item.File, item.Status == DraftStatus.Decide ? "（人間が決めて書く）" : $"custos draft accept {item.Id}{(item.Direction == DraftDirection.Loosen ? " --reason <理由>" : string.Empty)}", 0, "drafts/index.yaml " + string.Join(",", item.Evidence.Take(2))));
        }

        // 4. 観測したが、局面の宣言がない入力
        var inPhases = config.Authority.Phases.Values.SelectMany(p => p.Allowed.Values.SelectMany(v => v)).ToHashSet(StringComparer.Ordinal);
        foreach (var input in config.Authority.Inputs.Values.Where(i => i.Kind == "event" && !inPhases.Contains(i.Target)))
        {
            rows.Add(new NextDeclaration(4, $"入力 {input.Target} を、どの局面で誰が送ってよいかを宣言する", "authority.yaml", $"phases: {{ <局面>: {{ allowed: {{ <送り手>: [{input.Target}] }} }} }}", 0, "authority.yaml の inputs"));
        }

        // 5. 重大度の高い種類（結果、隠し情報、なりすまし。第26.2節）に関わるのに、不変条件がない状態
        var invariants = config.Invariants?.Invariants ?? [];
        foreach (var key in config.State.Keys.Values.Where(k => k.Source is SqlSource && config.Authority.Resolve(k.Name).Scope == Scope.Economy && !invariants.Any(i => (i.Query ?? string.Empty).Contains(k.Name.Split('.').Last(), StringComparison.OrdinalIgnoreCase))).Take(5))
        {
            rows.Add(new NextDeclaration(5, $"状態 {key.Name} の不変条件（保存則、範囲、一致）を書く", "invariants.yaml", "- { id: …, severity: high, stage: 1, sql: \"SELECT … WHERE <違反>\" }", 0, "state.yaml"));
        }

        return rows.OrderBy(r => r.Order).ThenByDescending(r => r.Resolves).ToList();
    }

    private static bool Matches(DraftItem item, string declaration)
    {
        var parts = declaration.Split(' ', 2);
        return parts.Length == 2 && parts[0] switch
        {
            "visibility" => item.Path == $"state.{parts[1]}.visibility",
            "security" => item.File == "security.yaml" && (item.Summary.Contains(parts[1], StringComparison.Ordinal) || DbSchema.SnakeCase(parts[1].Replace('.', '_')) == item.Value.Replace('.', '_')),
            "sent" => item.Path == $"sent.{parts[1]}.paths[]",
            _ => false,
        };
    }

    private static string KeyHint(ConfigSet config, string target)
    {
        var parts = target.Split('.');
        if (parts.Length == 2)
        {
            var key = config.State.Keys.Values.FirstOrDefault(k => k.Source is SqlSource s && s.Sql.Contains(parts[0], StringComparison.Ordinal) && s.Sql.Contains(parts[1], StringComparison.Ordinal));
            return key?.Name ?? DbSchema.SnakeCase(parts[0]) + "." + DbSchema.SnakeCase(parts[1]);
        }

        return target;
    }

    /// <summary>最新の宣言待ち（宣言ごとの件数）。</summary>
    public static (IReadOnlyList<(string Declaration, int Count)> Items, string? Run) LatestPending(string resultsDir)
    {
        var runs = Path.Combine(resultsDir, "runs");
        if (!Directory.Exists(runs))
        {
            return ([], null);
        }

        foreach (var dir in Directory.GetDirectories(runs).OrderDescending(StringComparer.Ordinal))
        {
            var file = Path.Combine(dir, "pending-declarations.json");
            if (File.Exists(file))
            {
                var list = JsonNode.Parse(File.ReadAllText(file)) as JsonArray ?? [];
                return (list.OfType<JsonObject>().Select(o => (o["declaration"]?.ToString() ?? string.Empty, o["findings"]?.GetValue<int>() ?? 0)).ToList(), Path.GetFileName(dir));
            }
        }

        return ([], null);
    }

    /// <summary>件数の書き方。</summary>
    public static string Count(int n) => n.ToString(CultureInfo.InvariantCulture);
}
