using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Judging;
using Custos.Core.Util;

namespace Custos.Core.Agents;

/// <summary>修正の結果。</summary>
public sealed record FixResult(string BugId, bool Committed, string? Commit, string Detail);

/// <summary>ループ1周の結果。</summary>
public sealed record LoopIteration(int Iteration, int Assigned, int Reports, int ValidReports, int BugReports, int MachineFindings, IReadOnlyList<string> NewBugs, IReadOnlyList<FixResult> Fixes, double Coverage, JsonObject SandboxCheck);

/// <summary>
/// 修正役に渡すもの（設計書 第12.6節：何が失敗したかは渡し、どう判定しているかは渡さない）と、修正のコミットの1行目、
/// 不具合を見つけた探索のレポートの探し方。ループ（custos loop）と、登録簿の不具合を単独で直す custos fix が使う。
/// </summary>
public static class FixHandoff
{
    /// <summary>修正役に渡す、不具合の症状と再現の手がかり。</summary>
    public static string Reproduction(string bugId, IEnumerable<(string Fingerprint, string BugId, bool Created)> registered, IReadOnlyList<Finding> findings, IEnumerable<TrialReport> reports)
    {
        ArgumentNullException.ThrowIfNull(registered);
        ArgumentNullException.ThrowIfNull(findings);
        var reportList = (reports ?? []).ToList();
        var text = new System.Text.StringBuilder();
        foreach (var fingerprint in registered.Where(r => r.BugId == bugId).Select(r => r.Fingerprint).Distinct(StringComparer.Ordinal))
        {
            foreach (var finding in findings.Where(f => f.Fingerprint == fingerprint).Take(1))
            {
                text.AppendLine("- 症状：" + finding.Summary);
                foreach (var report in reportList.Where(r => r.Result == "bug" && finding.Summary.Contains(r.TargetId, StringComparison.Ordinal)).Take(1))
                {
                    text.AppendLine("  探索役が送った操作（利用者、イベント、引数）：" + Json.SerializeCompact(report.Actions.Select(a => new { a.User, a.Event, a.Args })));
                }
            }
        }

        return text.Length == 0 ? $"登録簿の {bugId}（症状の記録が見つからない）" : text.ToString();
    }

    /// <summary>
    /// 登録簿の不具合（custos fix）の再現の手がかり：見つけた探索のレポートの notes（症状）と、送った操作。レポートがなければ登録簿の題名と詳細。
    /// 操作は長いと切り詰める（探索役は数百件の操作を書くことがある）。
    /// </summary>
    public static string ReproductionFromReport(string bugId, string? title, string? detail, TrialReport? report, int maxActionsChars = 20_000)
    {
        var text = new System.Text.StringBuilder();
        if (report != null)
        {
            text.AppendLine("- 症状（探索役のレポート）：" + report.Notes);
            var actions = Json.SerializeCompact(report.Actions.Select(a => new { a.User, a.Event, a.Args }));
            text.AppendLine("  探索役が送った操作（利用者、イベント、引数）：" + (actions.Length > maxActionsChars ? actions[..maxActionsChars] + "…（以降は省略）" : actions));
        }
        else if (title != null)
        {
            text.AppendLine("- 症状：" + title);
            if (detail != null)
            {
                text.AppendLine("  " + detail);
            }
        }

        return text.Length == 0 ? $"登録簿の {bugId}（症状の記録が見つからない）" : text.ToString();
    }

    /// <summary>
    /// 修正のコミットの1行目：「fix: 不具合の要約（ID、修正役）」。要約は登録簿の題名から、探索の定型の前置き（「探索で見つかった不具合（…）：」「要約：」）を除き、
    /// 長ければ切る。題名がなければ「fix: ID の修正（修正役）」（以前は常にこれで、履歴から何を直したか分からなかった）。
    /// </summary>
    public static string FixSubject(string bugId, string? title, string agent)
    {
        var text = (title ?? string.Empty).Trim();
        text = System.Text.RegularExpressions.Regex.Replace(text, "^探索で見つかった不具合（[^）]*）：", string.Empty);
        text = System.Text.RegularExpressions.Regex.Replace(text, "^要約：", string.Empty);
        text = text.Split('\n')[0].Trim().TrimEnd('…');
        if (text.StartsWith('【') || text.Length == 0)
        {
            return $"fix: {bugId} の修正（修正役 {agent}）";
        }

        const int max = 72;
        var head = text.Length > max ? text[..max] + "…" : text;
        return $"fix: {head}（{bugId}、修正役 {agent}）";
    }

    /// <summary>
    /// 登録簿の不具合を見つけた探索のレポートを探す。まず bug_ids にその ID があるもの。なければ（以前のループはレポートのファイルに ID を書いていなかった）、
    /// 題名「探索で見つかった不具合（確認対象）：…」の確認対象が同じで、結果が bug のレポートのうち、見つかった時刻の前に始まった最後の実行のもの。
    /// runs は results/runs の実行のディレクトリ。
    /// </summary>
    public static TrialReport? FindReportForBug(string runsDir, string bugId, string? title, DateTimeOffset foundAt)
    {
        if (!Directory.Exists(runsDir))
        {
            return null;
        }

        var runs = Directory.GetDirectories(runsDir).OrderDescending(StringComparer.Ordinal).ToList();
        var target = title == null ? null : System.Text.RegularExpressions.Regex.Match(title, "^探索で見つかった不具合（(?<target>[^）]+)）") is { Success: true } m ? m.Groups["target"].Value : null;
        TrialReport? byTarget = null;
        foreach (var run in runs)
        {
            var trials = Path.Combine(run, "trials");
            if (!Directory.Exists(trials))
            {
                continue;
            }

            var started = StartedAt(run);
            foreach (var file in Directory.GetFiles(trials, "report.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                TrialReport? report;
                try
                {
                    report = System.Text.Json.JsonSerializer.Deserialize<TrialReport>(File.ReadAllText(file), Json.Options);
                }
                catch (System.Text.Json.JsonException)
                {
                    continue;
                }

                if (report == null)
                {
                    continue;
                }

                if (report.BugIds.Contains(bugId, StringComparer.Ordinal))
                {
                    return report;
                }

                if (byTarget == null && target != null && report.TargetId == target && report.Result == "bug" && started is { } at && at <= foundAt)
                {
                    byTarget = report;
                }
            }
        }

        return byTarget;
    }

    private static DateTimeOffset? StartedAt(string runDir)
    {
        var path = Path.Combine(runDir, "run.json");
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path))?["started_at"]?.GetValue<string>() is { } text
                ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture)
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
