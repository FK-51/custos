using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Calibration;
using Custos.Core.Util;

namespace Custos.Statistics.Sampling;

/// <summary>測定の集計（<see cref="VerifierSensitivity.Tally"/>）。</summary>
public sealed record VerifierTally(int AllTotal, int AllFlagged, int MissedTotal, int MissedFlagged, int AllFlaggedRaw, int MissedFlaggedRaw);

/// <summary>
/// 検証役の感度（設計書 第21.2節）。校正で探索が見落とした校正用バグの証拠を、結論を伏せて検証役に見せ、何割を「誤り」と指摘できたかを測る。
/// すべての校正用バグの証拠で測った感度もあわせて出し、低い方（95%信頼区間の下限）を使う。測定値は校正のたびに累積する（data/calibration/verifier.jsonl）。
/// AI の検証役の「誤り」の指摘は、仲裁役（アダプタの仲裁役。感度の測定では校正用バグとの照合）が、校正用バグの誤りを指していて記録で裏付けられるかを確かめ、合うものだけを数える。
/// 2026-11-29、Haiku の測定で、指摘の多くが校正用バグと関係のない通信の読み違い（choices が1つの通知、山札切れの比べ合い、deadline のミリ秒）で、
/// 理由を見ずに数えた感度（91 %）は見かけだけ高かった。理由を確かめていない AI の検証役の測定は、累積に数えない。
/// </summary>
public static class VerifierSensitivity
{
    /// <summary>感度の基準（第21.3節。これを下回る種類は、AI での検証をやめて人間の担当にする）。</summary>
    public const double Threshold = 0.7;

    /// <summary>測定の累積の置き場所（data/calibration/verifier.jsonl）。</summary>
    public static string HistoryPath(Workspace workspace) => Path.Combine(workspace.DataDir, "calibration", "verifier.jsonl");

    /// <summary>代役（機械判定）の検証役か。代役の指摘は所見のキーで、パッチなしの証拠でも出るキーを除いて数える（理由の照合はしない）。</summary>
    public static bool IsScripted(string agent) => agent == "scripted";

    /// <summary>
    /// 測定の行（seed、explore_detected、verdict、reason_match）を集計する。パッチなし（seed が base）と、判定できなかったもの（unknown）は数えない。
    /// checkReasons のときは、「誤り」と言ったもののうち、仲裁役が理由を校正用バグと合う（match）としたものだけを指摘に数える
    /// （no_match・unclear・仲裁役が動かなかったものは数えない。感度を高く見積もらない側に倒す）。
    /// </summary>
    public static VerifierTally Tally(IEnumerable<JsonObject> rows, bool checkReasons)
    {
        ArgumentNullException.ThrowIfNull(rows);
        int allTotal = 0, allFlagged = 0, missedTotal = 0, missedFlagged = 0, allRaw = 0, missedRaw = 0;
        foreach (var row in rows.Where(r => r["seed"]?.ToString() != "base"))
        {
            var verdict = row["verdict"]?.ToString();
            if (verdict is not ("bug" or "no_bug"))
            {
                continue;
            }

            var missed = row["explore_detected"]?.GetValue<bool>() != true;
            var raw = verdict == "bug";
            var counted = raw && (!checkReasons || row["reason_match"]?["decision"]?.ToString() == "match");
            allTotal++;
            allRaw += raw ? 1 : 0;
            allFlagged += counted ? 1 : 0;
            if (missed)
            {
                missedTotal++;
                missedRaw += raw ? 1 : 0;
                missedFlagged += counted ? 1 : 0;
            }
        }

        return new VerifierTally(allTotal, allFlagged, missedTotal, missedFlagged, allRaw, missedRaw);
    }

    /// <summary>
    /// 累積した感度（その検証役の、すべての測定の合計）。見落としたものと、すべてのものの、それぞれの 95% 信頼区間の下限のうち低い方を使う。
    /// 見落としたものが1件もなければ、すべてのもので出す。測定がなければ null。
    /// 数えない測定：excluded（後から測り方の誤りが分かったもの。note に理由）と、指摘の理由を確かめていない AI の検証役の測定（reason_checked がない）。
    /// </summary>
    public static (double Used, double? Missed, double? All, int MissedTotal, int AllTotal)? Cumulative(Workspace workspace, string agent)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var path = HistoryPath(workspace);
        if (!File.Exists(path))
        {
            return null;
        }

        int allTotal = 0, allFlagged = 0, missedTotal = 0, missedFlagged = 0;
        foreach (var node in File.ReadAllLines(path).Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)).OfType<JsonNode>()
            .Where(n => n["agent"]?.ToString() == agent && n["excluded"]?.GetValue<bool>() != true && (IsScripted(agent) || n["reason_checked"]?.GetValue<bool>() == true)))
        {
            allTotal += node["all_total"]?.GetValue<int>() ?? 0;
            allFlagged += node["all_flagged"]?.GetValue<int>() ?? 0;
            missedTotal += node["missed_total"]?.GetValue<int>() ?? 0;
            missedFlagged += node["missed_flagged"]?.GetValue<int>() ?? 0;
        }

        if (allTotal == 0)
        {
            return null;
        }

        double? all = Proportions.ClopperPearson(allFlagged, allTotal, 0.95).Lower;
        double? missed = missedTotal == 0 ? null : Proportions.ClopperPearson(missedFlagged, missedTotal, 0.95).Lower;
        var used = missed is { } m ? Math.Min(m, all.Value) : all.Value;
        return (used, missed, all, missedTotal, allTotal);
    }

    /// <summary>表示用の文字列。</summary>
    public static string Describe(VerifierMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        static string Rate(int hit, int total) => total == 0 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{hit}/{total}（{(double)hit / total:P0}）");
        var baseNote = m.BaseVerdict switch
        {
            null => string.Empty,
            "bug" => $"。パッチなしの証拠も「誤り」と判定した（仲裁役：{m.BaseRuling ?? "-"}）",
            _ => $"。パッチなしの証拠は {m.BaseVerdict}",
        };
        var raw = m.ReasonChecked
            ? string.Create(CultureInfo.InvariantCulture, $"（理由が校正用バグと合うものだけを数えた。理由を確かめる前は、見落としたもので {m.MissedFlaggedRaw}、すべてで {m.AllFlaggedRaw}）")
            : string.Empty;
        return $"検証役（{m.Agent}）：探索が見落とした校正用バグの証拠で {Rate(m.MissedFlagged, m.MissedTotal)}、すべての校正用バグの証拠で {Rate(m.AllFlagged, m.AllTotal)} を「誤り」と指摘した{raw}{baseNote}";
    }
}
