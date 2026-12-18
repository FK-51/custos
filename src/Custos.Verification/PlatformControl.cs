using System.Diagnostics;
using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Drivers;
using Custos.Core.Foundations;

namespace Custos.Verification;

/// <summary>
/// リセットと完了待ち（共通コアの部品が使う）。ドライバ（プロトコルを知る分）と基盤（DB と隔離の分）を、決まった順に組み合わせる。
/// </summary>
public static class PlatformControl
{
    /// <summary>
    /// スナップショットの状態に戻す（custos reset）。ドライバのリセットの前（利用者側の接続の片付け、残す異常の当たった回数の保存）→
    /// 基盤のリセット（ブラウザの片付け、アプリの停止、接続の切断、DB の差し替え、起動、応答の待ち）→ ドライバのリセットの後（残す異常の有効にし直し）→
    /// 完了待ち → スナップショットとの比較。返り値の matches が true なら、戻した状態がスナップショットと一致した。
    /// skipDbReplace は、わざと壊す確認（B-1：DB を戻さない）。
    /// </summary>
    public static async Task<JsonObject> ResetAsync(this IPlatform platform, string snapshot, bool skipDbReplace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var stopwatch = Stopwatch.StartNew();
        platform.Log($"リセットします（{snapshot}）");
        await platform.Driver.ResetAsync(ResetPhase.Before, cancellationToken).ConfigureAwait(false);
        await platform.Foundation.RestoreAsync(snapshot, skipDbReplace, cancellationToken).ConfigureAwait(false);
        await platform.Driver.ResetAsync(ResetPhase.After, cancellationToken).ConfigureAwait(false);
        await platform.SettleAsync(TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var result = await platform.Foundation.CompareSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        result["seconds"] = Math.Round(stopwatch.Elapsed.TotalSeconds, 2);
        return result;
    }

    /// <summary>
    /// 通信と状態の更新が、quiet の間止まるまで待つ（上限 timeout）。通信の動きはドライバ（生存確認と長いポーリングを除く）、
    /// DB の書き込みは基盤で見る。返り値の LastSeq は、生の通信の記録の通し番号。
    /// </summary>
    public static async Task<SettleResult> SettleAsync(this IPlatform platform, TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var stopwatch = Stopwatch.StartNew();
        string? lastDb = null;
        var dbStableSince = stopwatch.Elapsed;
        var detail = string.Empty;
        while (stopwatch.Elapsed < timeout)
        {
            var activity = platform.Driver.Activity();
            var db = await platform.Foundation.DbStampAsync(cancellationToken).ConfigureAwait(false);
            if (db != lastDb)
            {
                lastDb = db;
                dbStableSince = stopwatch.Elapsed;
            }

            var networkQuietFor = activity.LastActivity == DateTimeOffset.MinValue ? TimeSpan.MaxValue : DateTimeOffset.UtcNow - activity.LastActivity;
            var dbQuietFor = stopwatch.Elapsed - dbStableSince;
            detail = $"通信の静止 {(networkQuietFor == TimeSpan.MaxValue ? "（通信なし）" : $"{networkQuietFor.TotalMilliseconds:0} ms")}、DB の静止 {dbQuietFor.TotalMilliseconds:0} ms、処理中の要求 {activity.OpenRequests}";
            if (activity.OpenRequests == 0 && networkQuietFor >= quiet && dbQuietFor >= quiet)
            {
                var lastSeq = platform.Foundation.TrafficSeq();
                platform.Foundation.RecordSettle(new SettleNote(DateTimeOffset.UtcNow, lastSeq, true));
                return new SettleResult(true, Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1), detail, lastSeq);
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return new SettleResult(false, Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1), "上限の時間を過ぎました：" + detail, platform.Foundation.TrafficSeq());
    }
}
