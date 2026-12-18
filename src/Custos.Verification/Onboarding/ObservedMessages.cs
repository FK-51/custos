using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Onboarding;
using Custos.Core.Util;

namespace Custos.Verification.Onboarding;

/// <summary>
/// 観測の通信を、事実から読む（設計書 第24.10節、第24.11節）。観測の範囲は、基盤の生の通信の記録の通し番号（両端を含む）。
/// </summary>
public static class ObservedMessages
{
    /// <summary>利用者側から見たアプリの入口。</summary>
    public static Uri Entry(IPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.Foundation.PublicUrl ?? throw new CustosException("利用者側から見たアプリの入口がありません");
    }

    /// <summary>
    /// 範囲の、名前の付いたイベントと確認応答（バイナリの添付を伴うものは、添付がそろったものを含む）。確認応答は、同じ接続の逆向きの要求の対応づけの番号から、
    /// どのイベントへの返事かを引く。送り手・受け手は事実の接続（Socket.IO では Engine.IO のセッション）。seq は事実の通し番号。
    /// </summary>
    public static IReadOnlyList<ObservedMessage> FromFacts(IReadOnlyList<Fact> facts, long fromInclusive, long toInclusive)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var pending = new Dictionary<(string Connection, MessageDirection Direction, string Correlation), string>();
        var messages = new List<ObservedMessage>();
        foreach (var message in facts.WithinRaw(fromInclusive - 1, toInclusive).OfType<MessageFact>())
        {
            if (message.Connection.StartsWith("conn-", StringComparison.Ordinal))
            {
                continue;
            }

            var dir = message.Direction == MessageDirection.ToApp ? "c2s" : "s2c";
            var payload = message.Payload as JsonArray ?? (message.Payload is { } single ? new JsonArray(single.DeepClone()) : []);
            if (message.IsNamed())
            {
                if (message.Correlation is { } correlation)
                {
                    pending[(message.Connection, message.Direction, correlation)] = message.Name ?? string.Empty;
                }

                messages.Add(new ObservedMessage(message.Seq, dir, "event", message.Name, message.Connection, (JsonArray)payload.DeepClone(), message.At));
            }
            else if (message.Channel == MessageChannel.Response && message.Correlation is { } ack && long.TryParse(ack, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                // 返事の向きは、要求と逆
                var requestDirection = message.Direction == MessageDirection.FromApp ? MessageDirection.ToApp : MessageDirection.FromApp;
                pending.TryGetValue((message.Connection, requestDirection, ack), out var name);
                messages.Add(new ObservedMessage(message.Seq, dir, "ack", name, message.Connection, (JsonArray)payload.DeepClone(), message.At));
            }
        }

        return messages;
    }

    /// <summary>観測の要約（イベントの種類ごとの数、接続の数、対局の始まりと終わりの数の推定）を、事実から作る。</summary>
    public static string Summarize(IReadOnlyList<Fact> facts, long fromInclusive, long toInclusive)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var entries = facts.WithinRaw(fromInclusive - 1, toInclusive).OfType<MessageFact>()
            .Select(m => (
                m.Direction == MessageDirection.ToApp ? "c2s" : "s2c",
                m.IsNamed() ? m.Name : null,
                m.Connection.StartsWith("conn-", StringComparison.Ordinal) ? null : m.Connection,
                "eio"));
        return ObservationSummary.Summarize(entries);
    }
}
