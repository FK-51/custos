using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Util;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Verification.Judges;

namespace Custos.Verification.Agents;

/// <summary>
/// レポートの機械チェック（設計書 第21.1節「手順の不一致」、第21.5節）。全件を自動で確認する。
/// - 形式：必須の項目、結果の値、確認対象が台帳にあるか
/// - 手順：書いてある操作が、通信の事実に実際にあるか（その利用者の接続から、同じイベントと値。値は正規化した JSON で比べる）
/// - 証拠：ファイルがあるか、スクリーンショットが真っ白でないか、通信の記録の範囲が空でないか
/// - 状況：状況の型に条件があれば、記録の範囲で本当にその状況に到達したか
/// - 再生ID：記録のセッションと範囲を指しているか
/// </summary>
public sealed class ReportChecker : IReportChecker
{
    private readonly IPlatform _platform;
    private readonly LedgerDefinition _definition;
    private readonly Dictionary<string, LedgerEntry> _ledger;

    /// <summary>作る。</summary>
    public ReportChecker(IPlatform platform, LedgerDefinition definition, IReadOnlyList<LedgerEntry> ledger)
    {
        _platform = platform;
        _definition = definition;
        _ledger = ledger.ToDictionary(e => e.Id, StringComparer.Ordinal);
    }

    /// <summary>
    /// 手順の照合：書いてある操作が、その利用者の接続から送られたイベントとして事実にあるか。
    /// users の値は接続の識別子（アプリが付けたもの。Socket.IO なら socket.id）。接続を作り直した利用者は、カンマか空白で区切って並べてよい。
    /// connectionToAppId は、事実の接続からアプリが付けた識別子への対応（<see cref="FactQueries.AppIds"/>。セッションのはじめから）。
    /// 返り値の Unmapped は、操作に出てくるのに、事実にある識別子が users に書かれていない利用者。
    /// </summary>
    public static (int Matched, IReadOnlyList<string> Unmapped) MatchSteps(IReadOnlyList<TrialAction> actions, IReadOnlyDictionary<string, string> users, IReadOnlyDictionary<string, string> connectionToAppId, IEnumerable<MessageFact> messages)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(connectionToAppId);
        ArgumentNullException.ThrowIfNull(messages);
        var socketToSids = connectionToAppId.GroupBy(p => p.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(p => p.Key).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var userSids = users.ToDictionary(
            p => p.Key,
            p => (p.Value ?? string.Empty).Split(UserSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .SelectMany(id => socketToSids.TryGetValue(id, out var set) ? set : [])
                .ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var unmapped = actions.Select(a => a.User).Distinct(StringComparer.Ordinal).Where(u => !userSids.TryGetValue(u, out var s) || s.Count == 0).ToList();
        // 利用者が送った名前の付いたイベント（バイナリの添付を伴うものを除く。いままでの記録の event と同じ）
        var sent = messages.Where(m => m.Direction == MessageDirection.ToApp && m.IsNamed() && !m.Binary && !m.Connection.StartsWith("conn-", StringComparison.Ordinal)).ToList();
        var matched = 0;
        foreach (var action in actions)
        {
            var sids = userSids.TryGetValue(action.User, out var set) ? set : [];
            var wanted = FactJson.Canonical(action.Args);
            if (sent.Any(m => sids.Contains(m.Connection) && m.Name == action.Event && FactJson.Canonical(m.Payload ?? new JsonArray()) == wanted))
            {
                matched++;
            }
        }

        return (matched, unmapped);
    }

    private static readonly char[] UserSeparators = [',', ' ', '\t', '\n'];

    /// <summary>確かめる。runDir は証拠の相対パスの基準。</summary>
    public async Task<ReportCheck> CheckAsync(TrialReport report, string runDir, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(report.TrialId) || string.IsNullOrWhiteSpace(report.TargetId))
        {
            problems.Add("試行IDか確認対象のIDがない");
        }

        if (report.Result is not ("bug" or "no_bug"))
        {
            problems.Add($"結果が bug でも no_bug でもない：{report.Result}");
        }

        var free = report.TargetId.StartsWith("free:", StringComparison.Ordinal);
        _ledger.TryGetValue(report.TargetId, out var entry);
        if (!free && entry == null)
        {
            problems.Add($"確認対象が台帳にない：{report.TargetId}");
        }

        // 再生ID：記録のセッションと範囲
        var sessionDir = Path.Combine(_platform.Workspace.RecordsDir, report.RecordsSession);
        if (report.ReplayId != $"records:{report.RecordsSession}:{report.RecordsFrom.ToString(CultureInfo.InvariantCulture)}-{report.RecordsTo.ToString(CultureInfo.InvariantCulture)}" || !Directory.Exists(sessionDir))
        {
            problems.Add($"再生IDが記録を指していない：{report.ReplayId}");
        }

        // 手順：書いてある操作が通信の事実にあるか（レポートのセッションの事実。範囲は生の通信の通し番号）
        var facts = Directory.Exists(sessionDir) ? _platform.DriverFor(report.RecordsSession).Facts(0) : null;
        var matched = 0;
        if (report.Actions.Count == 0)
        {
            problems.Add("試した操作が書かれていない");
        }
        else if (facts != null)
        {
            var window = facts.WithinRaw(report.RecordsFrom, report.RecordsTo).OfType<MessageFact>().ToList();
            var steps = MatchSteps(report.Actions, report.Users, facts.AppIds(), window);
            matched = steps.Matched;
            if (steps.Unmapped.Count > 0)
            {
                problems.Add($"users に、記録にある socket.id が書かれていない利用者：{string.Join("、", steps.Unmapped)}");
            }

            if (matched < report.Actions.Count)
            {
                problems.Add($"手順の不一致：書いてある操作 {report.Actions.Count} 件のうち、記録にあるのは {matched} 件");
            }
        }

        // 証拠
        var evidenceValid = 0;
        foreach (var evidence in report.Evidence)
        {
            var path = Path.Combine(runDir, evidence.Path);
            if (!File.Exists(path))
            {
                problems.Add($"証拠のファイルがない：{evidence.Path}");
                continue;
            }

            if (evidence.Kind == "screenshot")
            {
                var stats = Png.Stats(Png.Decode(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)));
                if (stats.LooksBlank)
                {
                    problems.Add($"スクリーンショットが真っ白：{evidence.Path}");
                    continue;
                }
            }

            evidenceValid++;
        }

        if (report.Evidence.Count == 0)
        {
            problems.Add("証拠がない");
        }

        // 状況：条件があれば、記録の範囲で到達したか
        bool? reached = null;
        if (entry != null && _definition.Situations.TryGetValue(entry.Situation, out var situation) && situation.ConditionSql != null)
        {
            // レポートのセッションと範囲の事実で確かめる（いまの検証環境の記録ではなく）。表の seq は事実の通し番号なので、
            // {from} と {to} も、範囲の端の事実の通し番号に置き換える
            var sessionFacts = facts ?? [];
            var http = _platform.Foundation.HttpExchanges(report.RecordsFrom, report.RecordsTo, report.RecordsSession);
            using var db = await RecordsDatabase.BuildAsync(_platform, sessionFacts, http, report.RecordsFrom, report.RecordsTo, withApp: false, cancellationToken).ConfigureAwait(false);
            var factFrom = sessionFacts.Where(f => f.Origin.Stream == RawStreams.Traffic && f.Origin.Last <= report.RecordsFrom).Select(f => f.Seq).DefaultIfEmpty(0).Max();
            var factTo = sessionFacts.Where(f => f.Origin.Stream == RawStreams.Traffic && f.Origin.Last <= report.RecordsTo).Select(f => f.Seq).DefaultIfEmpty(0).Max();
            var condition = situation.ConditionSql
                .Replace("{from}", factFrom.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{to}", factTo.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{target}", entry.Target.Replace("'", "''", StringComparison.Ordinal), StringComparison.Ordinal);
            try
            {
                reached = db.Query(condition).Rows.Count > 0;
            }
            catch (Microsoft.Data.Sqlite.SqliteException e)
            {
                problems.Add($"状況の条件を評価できない：{e.Message}");
            }

            if (reached == false)
            {
                problems.Add($"状況「{situation.Description}」に到達した記録がない");
            }
        }

        return new ReportCheck(report.TrialId, problems.Count == 0, problems, matched, report.Actions.Count, reached, evidenceValid);
    }
}
