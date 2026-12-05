using System.Globalization;
using System.Text.Json.Nodes;

namespace Custos.Core.Calibration;

/// <summary>層ごとの検出率（第7章、第19.6節、第19.11節）。</summary>
public sealed record LayerDetection(string Layer, int Seeded, int Detected, double Rate, double Lower, double Upper, bool Estimable);

/// <summary>校正の結果。</summary>
public sealed record CalibrationResult(string Id, DateTimeOffset At, IReadOnlyList<string> Seeds, IReadOnlyList<string> Detected, IReadOnlyList<LayerDetection> Layers, double? OverallLower, int RealBugs, double? ResidualUpper, string Basis);

/// <summary>
/// カナリア1件の結果。Exercised は、異常の箇所を実際に通ったか（テスト用APIの hits。分からなければ null）。
/// 通らなかった試行は見逃しではないので、検出率に数えない。
/// </summary>
public sealed record CanaryResult(string Name, string Method, bool Applied, bool Detected, string Detail, bool? Exercised = null, int Games = 0);

/// <summary>
/// カナリアの履歴（data/calibration/canaries.jsonl）の数え方（第19.7節）。カナリアの表示、成熟度、リリース判定で同じものを使う。
/// </summary>
public static class CanaryHistory
{
    /// <summary>
    /// 検出率に数える試行か。数えないもの：異常が有効にならなかった（applied=false）、
    /// 異常の箇所を通らなかった（exercised=false）、後からフレームワークの誤りが分かり判定が当てにならない（excluded=true。note に理由）。
    /// </summary>
    public static bool Counts(JsonNode entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry["applied"]?.GetValue<bool>() != false && entry["exercised"]?.GetValue<bool>() != false && entry["excluded"]?.GetValue<bool>() != true;
    }

    /// <summary>
    /// 検出率に数える、直近のカナリアの実行の回数（2026-11-28 利用者の決定）。以前は全履歴の累積で、判定器が足りなかった頃
    /// （参照モデルがなかった頃）の見逃しが、判定器を足した後も検出率を下げ続けた。
    /// </summary>
    public const int RecentRuns = 3;

    /// <summary>
    /// 直近 <see cref="RecentRuns"/> 回の実行の検出率（data/calibration/canaries.jsonl）。数える試行がなければ null。
    /// カナリアの表示・成熟度・リリース判定で同じものを使う。
    /// </summary>
    public static double? CumulativeRate(string historyPath)
    {
        if (!File.Exists(historyPath))
        {
            return null;
        }

        var entries = File.ReadAllLines(historyPath).Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)).OfType<JsonNode>().ToList();
        var counted = RecentEntries(entries, RecentRuns).Where(Counts).ToList();
        return counted.Count == 0 ? null : (double)counted.Count(n => n["detected"]?.GetValue<bool>() == true) / counted.Count;
    }

    /// <summary>
    /// 直近 runs 回の実行の記録（数えない試行も含む）。実行の区切りは、記録の run（実行の ID）が変わったところ。
    /// run のない以前の記録は、同じカナリアが2度目に出たところ（1回の実行では同じカナリアを2度使わない）か、30分以上空いたところで区切る。
    /// </summary>
    public static IReadOnlyList<JsonNode> RecentEntries(IReadOnlyList<JsonNode> entries, int runs)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var groups = new List<List<JsonNode>>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? currentRun = null;
        DateTimeOffset? last = null;
        foreach (var entry in entries)
        {
            var run = entry["run"]?.ToString();
            var name = entry["name"]?.ToString() ?? string.Empty;
            DateTimeOffset? at = DateTimeOffset.TryParse(entry["at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
            var boundary = groups.Count == 0
                || (run != null || currentRun != null
                    ? !string.Equals(run, currentRun, StringComparison.Ordinal)
                    : names.Contains(name) || (at is { } a && last is { } l && a - l > TimeSpan.FromMinutes(30)));
            if (boundary)
            {
                groups.Add([]);
                names.Clear();
            }

            groups[^1].Add(entry);
            names.Add(name);
            currentRun = run;
            last = at ?? last;
        }

        return groups.Skip(Math.Max(0, groups.Count - runs)).SelectMany(g => g).ToList();
    }
}

/// <summary>検証役の判定（bug / no_bug / unknown）と理由。Seqs は根拠に挙げた記録の seq（AI の検証役が挙げたとき）。</summary>
public sealed record BlindVerdict(string Verdict, string Detail, IReadOnlyList<long>? Seqs = null);

/// <summary>仲裁役の判断。Decision は判断の種類ごとの値（アダプタの仲裁役が決める）。By は判断した者（arbiter:&lt;モデル&gt;、human など）。</summary>
public sealed record ArbiterRuling(string Decision, string Reason, string By)
{
    /// <summary>JSON にする（結果のファイルに残す）。</summary>
    public JsonObject ToJson() => new() { ["decision"] = Decision, ["reason"] = Reason, ["by"] = By };
}

/// <summary>1回の測定の結果。</summary>
/// <param name="AllFlagged">すべての校正用バグの証拠のうち、指摘した件数（理由を確かめたときは、理由が校正用バグと合うものだけ）。</param>
/// <param name="MissedFlagged">探索が見落とした校正用バグの証拠のうち、指摘した件数（同上）。</param>
/// <param name="ReasonChecked">指摘の理由を仲裁役で確かめたか（AI の検証役。第21.2節）。</param>
/// <param name="AllFlaggedRaw">理由を確かめる前の、「誤り」と言った件数（すべて）。</param>
/// <param name="MissedFlaggedRaw">理由を確かめる前の、「誤り」と言った件数（見落としたもの）。</param>
/// <param name="BaseRuling">パッチなしの証拠で「誤り」と言ったときの、仲裁役の判断（confirmed なら、アプリの本物の不具合の疑い）。</param>
public sealed record VerifierMeasurement(
    string Calibration,
    DateTimeOffset At,
    string Agent,
    int AllTotal,
    int AllFlagged,
    int MissedTotal,
    int MissedFlagged,
    IReadOnlyList<JsonObject> Rows,
    string? BaseVerdict = null,
    bool ReasonChecked = false,
    int AllFlaggedRaw = 0,
    int MissedFlaggedRaw = 0,
    string? BaseRuling = null);
