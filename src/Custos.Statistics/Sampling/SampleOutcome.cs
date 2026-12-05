using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Custos.Statistics.Sampling;

/// <summary>抜き取りの1件ごとの最後の扱い（第21.5節の4〜5）。</summary>
public enum SampleRowStatus
{
    /// <summary>誤りではない（検証役が誤りと言わなかった、または仲裁役か人間が読み違いとした）。</summary>
    NotError,

    /// <summary>確定した誤り（仲裁役が記録で裏付けた、または人間が誤りとした）。</summary>
    Error,

    /// <summary>判断待ち（検証役が誤りと言い、仲裁役が決められなかった、または仲裁役が動かなかった）。人間が判断するまで誤りに数える。</summary>
    Pending,
}

/// <summary>抜き取りの集計。</summary>
/// <param name="Flagged">検証役が誤りと言った件数。</param>
/// <param name="Confirmed">確定した誤り。</param>
/// <param name="Refuted">検証役が誤りと言ったが、仲裁役か人間が読み違いとしたもの。</param>
/// <param name="Pending">判断待ち（人間が判断するまで誤りに数える）。</param>
public sealed record SampleTally(int Flagged, int Confirmed, int Refuted, int Pending)
{
    /// <summary>上限の計算に使う誤りの件数（確定した誤りと判断待ち）。</summary>
    public int Errors => Confirmed + Pending;
}

/// <summary>
/// 抜き取りの食い違いの解消と集計（設計書 第21.5節の4〜5）。行（sample.json の rows）の verifier_verdict と resolution（仲裁役か人間の判断）から、
/// 1件ごとの扱いを決め、誤り率の上限を出す。判断待ちは誤りに数える（決着するまで、見落としの可能性を上限に残す）。
/// </summary>
public static class SampleOutcome
{
    /// <summary>1件の扱い。</summary>
    public static SampleRowStatus Status(JsonObject row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var decision = row["resolution"]?["decision"]?.ToString();
        return decision switch
        {
            "confirmed" => SampleRowStatus.Error,
            "refuted" => SampleRowStatus.NotError,
            _ => row["verifier_verdict"]?.ToString() == "bug" ? SampleRowStatus.Pending : SampleRowStatus.NotError,
        };
    }

    /// <summary>集計する。</summary>
    public static SampleTally Tally(IEnumerable<JsonObject> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var list = rows.ToList();
        var flagged = list.Count(r => r["verifier_verdict"]?.ToString() == "bug");
        var statuses = list.Select(r => (Row: r, Status: Status(r))).ToList();
        return new SampleTally(
            flagged,
            statuses.Count(s => s.Status == SampleRowStatus.Error),
            statuses.Count(s => s.Status == SampleRowStatus.NotError && s.Row["verifier_verdict"]?.ToString() == "bug"),
            statuses.Count(s => s.Status == SampleRowStatus.Pending));
    }

    /// <summary>誤り率の上限。抜き取りがなければ null。感度が 0（検証役が誤りを1件も指摘できない）なら出せない（1 とする）。感度が未測定なら 1 を仮定する。</summary>
    public static double? Upper(int errors, int sampled, double confidence, double? sensitivity)
        => sampled == 0 ? null : sensitivity is <= 0 ? 1.0 : Proportions.ErrorRateUpperBound(errors, sampled, confidence, sensitivity ?? 1.0);

    /// <summary>集計を表示する文。</summary>
    public static string Describe(SampleTally tally)
    {
        ArgumentNullException.ThrowIfNull(tally);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"検証役が誤りと判定 {tally.Flagged} 件");
        if (tally.Flagged > 0 || tally.Confirmed > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"（記録で裏付けられた誤り {tally.Confirmed} 件、読み違い {tally.Refuted} 件、判断待ち {tally.Pending} 件）");
        }

        text.Append(CultureInfo.InvariantCulture, $"。誤りに数える {tally.Errors} 件");
        return text.ToString();
    }
}
