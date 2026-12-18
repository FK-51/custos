using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;

namespace Custos.Verification.Kit;

/// <summary>しきい値（事実にできた割合の下限。件数とバイト数）。</summary>
public sealed record CoverageThresholds(double Records, double Bytes)
{
    /// <summary>
    /// 初めの値（決め打ち。作業指示書 タスク10：最初のアプリと参照アプリで測ってから決める）。参照アプリの段階1〜3の記録での測定値は、報告書（docs/adapter-kit-report.md）に書く。
    /// </summary>
    public static CoverageThresholds Default { get; } = new(0.90, 0.90);
}

/// <summary>
/// アダプタの常時の自己検査（作業指示書 タスク10）：本番アプリの毎回の実行で、ドライバが基盤の生の記録のどれだけを事実にできたか（件数とバイト数）、
/// 読めなかったものの種類と件数、読めなかった状態のキー、完了待ちが返った直後に生の記録に出来事が出た回数を測る。アプリの不具合とは別の「アダプタの範囲」の指摘にする。
/// </summary>
public static class AdapterCoverage
{
    /// <summary>完了待ちの直後とみなす時間。</summary>
    public static readonly TimeSpan AfterSettleWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>測る。</summary>
    public static JsonObject Measure(IFoundation foundation, IDriver driver, ConfigSet config, CoverageThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(foundation);
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(thresholds);
        var facts = driver.Facts(0);
        var index = foundation.TrafficIndex(0);
        var result = Compute(index, facts, foundation.Settles());

        // 読めなかった状態のキー（通信の中の状態で、値が一つも読めなかったもの）
        var unreadableKeys = new JsonArray();
        if (driver.Declaration.Has(DriverCapabilities.FactsState))
        {
            foreach (var key in config.State.Keys.Values.Where(k => k.Source is SocketSource).OrderBy(k => k.Name, StringComparer.Ordinal))
            {
                var source = (SocketSource)key.Source;
                if (driver.ReadState(new CommunicationStateKey(key.Name, source.Events, source.Path), 0).Count == 0)
                {
                    unreadableKeys.Add(key.Name);
                }
            }
        }

        result["unreadable_state_keys"] = unreadableKeys;
        // バイト数のしきい値は、アプリから利用者への向きで見る（利用者の側からの大きな壊れた入力は、フレームワークのファジングが送るもので、アプリが受け付けないことが多い）
        var records = result["records_ratio"]?.GetValue<double>() ?? 1;
        var bytes = result["from_app_bytes_ratio"]?.GetValue<double>() ?? 1;
        var below = new JsonArray();
        if (records < thresholds.Records)
        {
            below.Add($"事実にできた記録の割合 {records:P1} がしきい値 {thresholds.Records:P0} を下回る");
        }

        if (bytes < thresholds.Bytes)
        {
            below.Add($"アプリから届いたもののうち、事実にできたバイト数の割合 {bytes:P1} がしきい値 {thresholds.Bytes:P0} を下回る");
        }

        result["thresholds"] = new JsonObject { ["records"] = thresholds.Records, ["bytes"] = thresholds.Bytes };
        result["below_threshold"] = below;
        result["adapter_scope_findings"] = Findings(result);
        return result;
    }

    /// <summary>目録と事実と完了待ちから、割合と読めなかったものと完了待ちの後の出来事を数える（テストから呼ぶ）。</summary>
    public static JsonObject Compute(IReadOnlyList<TrafficRecordInfo> index, IReadOnlyList<Fact> facts, IReadOnlyList<SettleNote> settles)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(settles);

        // 事実の出どころの範囲（生の通信の記録の通し番号）
        var ranges = facts.Where(f => f.Origin.Stream == RawStreams.Traffic && f is not UnreadableFact).Select(f => (f.Origin.First, f.Origin.Last)).OrderBy(r => r.First).ToList();
        var unreadableRanges = facts.OfType<UnreadableFact>().Select(f => (f.Origin.First, f.Origin.Last)).ToList();
        bool Covered(long seq, List<(long First, long Last)> list)
        {
            foreach (var (first, last) in list)
            {
                if (first <= seq && seq <= last)
                {
                    return true;
                }
            }

            return false;
        }

        // 数える記録：中身のあるもの（長いポーリングの要求や空の応答は、事実にするものがない）。
        // 画面の部品（GET で取る HTML、スクリプト、スタイル、画像、フォント）は、どのドライバにとっても送受信ではないので、別に数える
        var content = index.Where(r => r.Bytes > 0 && !StaticAsset(r)).ToList();
        var assets = index.Where(r => r.Bytes > 0 && StaticAsset(r)).ToList();
        long coveredRecords = 0, coveredBytes = 0, totalBytes = 0, fromAppBytes = 0, fromAppCovered = 0;
        var uncoveredKinds = new Dictionary<string, (long Records, long Bytes)>(StringComparer.Ordinal);
        foreach (var record in content)
        {
            totalBytes += record.Bytes;
            if (!record.ToApp)
            {
                fromAppBytes += record.Bytes;
            }

            if (Covered(record.Seq, ranges))
            {
                coveredRecords++;
                coveredBytes += record.Bytes;
                if (!record.ToApp)
                {
                    fromAppCovered += record.Bytes;
                }
            }
            else
            {
                var kind = record.Kind + (Covered(record.Seq, unreadableRanges) ? "（読めなかった）" : string.Empty);
                var (r, b) = uncoveredKinds.GetValueOrDefault(kind);
                uncoveredKinds[kind] = (r + 1, b + record.Bytes);
            }
        }

        // 読めなかったもの：アプリから届いたもの（読めなかった事実と、決まりに合わない送受信）。利用者の側から送った壊れた形は、
        // フレームワーク自身（ファジング、攻撃役）が送ったものなので数えない
        var unreadable = facts.OfType<UnreadableFact>().Where(u => u.Direction != MessageDirection.ToApp).Select(u => Kind(u.Reason))
            .Concat(facts.OfType<MessageFact>().Where(m => !m.Valid && m.Direction == MessageDirection.FromApp).Select(m => "決まりに合わない：" + Kind(m.Error)))
            .GroupBy(k => k, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (JsonNode?)new JsonObject { ["kind"] = g.Key, ["count"] = g.Count() })
            .ToArray();

        // 完了待ちが返った直後（AfterSettleWindow の内で、次に利用者が何かを送るか接続するまで）に、アプリから利用者へアプリの出来事
        // （知らせ、要求、返事。生存確認と接続の枠を除く）が出た回数。次の操作への反応は数えない
        var messages = facts.OfType<MessageFact>().Where(m => m.Direction == MessageDirection.FromApp && !m.Keepalive && m.Channel is MessageChannel.Event or MessageChannel.Request or MessageChannel.Response).ToList();
        var actions = facts.OfType<MessageFact>().Where(m => m.Direction == MessageDirection.ToApp).Select(m => m.At)
            .Concat(facts.OfType<ConnectionFact>().Where(c => c.Event == ConnectionEvent.Opened).Select(c => c.At))
            .Order().ToList();
        var afterSettle = 0;
        var examples = new JsonArray();
        foreach (var settle in settles.Where(s => s.Settled))
        {
            var next = actions.FirstOrDefault(a => a > settle.At);
            var until = next != default && next < settle.At + AfterSettleWindow ? next : settle.At + AfterSettleWindow;
            var late = messages.FirstOrDefault(m => m.Origin.First > settle.LastRawSeq && m.At > settle.At && m.At < until);
            if (late != null)
            {
                afterSettle++;
                if (examples.Count < 5)
                {
                    examples.Add($"{settle.At:HH:mm:ss.fff} の完了待ちの {(late.At - settle.At).TotalMilliseconds:F0} ms 後に {late.Name ?? late.Channel.ToString()}");
                }
            }
        }

        return new JsonObject
        {
            ["records"] = content.Count,
            ["records_covered"] = coveredRecords,
            ["records_ratio"] = content.Count == 0 ? 1.0 : Math.Round((double)coveredRecords / content.Count, 4),
            ["records_without_content"] = index.Count(r => r.Bytes == 0),
            ["static_assets"] = new JsonObject { ["records"] = assets.Count, ["bytes"] = assets.Sum(a => a.Bytes) },
            ["bytes"] = totalBytes,
            ["bytes_covered"] = coveredBytes,
            ["bytes_ratio"] = totalBytes == 0 ? 1.0 : Math.Round((double)coveredBytes / totalBytes, 4),
            ["from_app_bytes"] = fromAppBytes,
            ["from_app_bytes_covered"] = fromAppCovered,
            ["from_app_bytes_ratio"] = fromAppBytes == 0 ? 1.0 : Math.Round((double)fromAppCovered / fromAppBytes, 4),
            ["uncovered_kinds"] = new JsonArray(uncoveredKinds.OrderByDescending(p => p.Value.Records).Select(p => (JsonNode?)new JsonObject { ["kind"] = p.Key, ["records"] = p.Value.Records, ["bytes"] = p.Value.Bytes }).ToArray()),
            ["unreadable"] = new JsonArray(unreadable),
            ["settles"] = settles.Count(s => s.Settled),
            ["events_after_settle"] = afterSettle,
            ["events_after_settle_examples"] = examples,
        };
    }

    /// <summary>画面の部品（GET の応答の HTML、スクリプト、スタイル、画像、フォント）か。</summary>
    public static bool StaticAsset(TrafficRecordInfo record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Method != "GET" || record.Kind != "http_response" || record.ContentType is not { } type)
        {
            return false;
        }

        return type is "text/html" or "text/css" or "application/javascript" or "text/javascript" or "application/wasm" or "image/svg+xml" or "application/json+map"
            || type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("font/", StringComparison.Ordinal);
    }

    /// <summary>アダプタの範囲の指摘（アプリの不具合とは別）。</summary>
    public static JsonArray Findings(JsonObject coverage)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        var findings = new JsonArray();
        foreach (var below in coverage["below_threshold"] as JsonArray ?? [])
        {
            findings.Add(below?.ToString());
        }

        foreach (var item in (coverage["unreadable"] as JsonArray ?? []).OfType<JsonObject>())
        {
            findings.Add($"読めなかったもの：{item["kind"]}（{item["count"]} 件）");
        }

        foreach (var key in coverage["unreadable_state_keys"] as JsonArray ?? [])
        {
            findings.Add($"読めなかった状態のキー：{key}");
        }

        if (coverage["events_after_settle"]?.GetValue<int>() is > 0 and var n)
        {
            findings.Add($"完了待ちが返った直後に出来事が出た：{n.ToString(CultureInfo.InvariantCulture)} 回（完了待ちが早く返っている疑い）");
        }

        return findings;
    }

    private static string Kind(string? reason)
    {
        var text = reason ?? "（理由なし）";
        var cut = text.IndexOfAny(['：', ':', '（', '(']);
        return (cut > 0 ? text[..cut] : text).Trim() is { Length: > 0 } kind ? (kind.Length > 60 ? kind[..60] : kind) : text;
    }
}
