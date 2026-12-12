using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Facts;
using Custos.Drivers.WebSocketIO.Wire;

namespace Custos.Web.SocketIO.Adapter;

/// <summary>
/// 作り替えの間だけの確かめ（アダプタ適合キットの作業指示書 タスク3）：ドライバの事実と、いままでの記録（events.jsonl の eio・ws の行）を、
/// 1対1に対応するかで比べる。行と事実を同じ形の鍵にして、多重集合として比べる（並びの順は、ポーリングの c2s で少し違うため見ない）。
/// 読み手が事実に移り終え、events.jsonl を書かなくなったら外す。
/// </summary>
public static class FactsComparison
{
    /// <summary>比べた結果。Missing はいままでの行にあって事実にないもの、Extra は事実にあっていままでの行にないもの。</summary>
    public sealed record Result(int Legacy, int Facts, IReadOnlyList<string> Missing, IReadOnlyList<string> Extra)
    {
        /// <summary>一致したか。</summary>
        public bool Same => Missing.Count == 0 && Extra.Count == 0;
    }

    /// <summary>比べる。</summary>
    public static Result Compare(IEnumerable<RecordEntry> legacy, IEnumerable<Fact> facts)
    {
        var left = legacy.Where(e => e.Kind is "eio" or "ws" && !(e.Kind == "eio" && e.Sio == "pending")).Select(LegacyKey).ToList();
        var right = facts.Select(FactKey).OfType<string>().ToList();
        var remaining = right.GroupBy(k => k, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var key in left)
        {
            if (remaining.TryGetValue(key, out var count) && count > 0)
            {
                remaining[key] = count - 1;
            }
            else
            {
                missing.Add(key);
            }
        }

        var extra = remaining.Where(p => p.Value > 0).SelectMany(p => Enumerable.Repeat(p.Key, p.Value)).Order(StringComparer.Ordinal).ToList();
        return new Result(left.Count, right.Count, missing, extra);
    }

    /// <summary>いままでの記録の行の鍵。</summary>
    public static string LegacyKey(RecordEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var dir = entry.Dir ?? "-";
        var sid = entry.Sid ?? "conn-" + entry.Conn.ToString(CultureInfo.InvariantCulture);
        if (entry.Kind == "ws")
        {
            return entry.Valid == false ? $"unreadable|{dir}|{sid}" : $"ws_{entry.Opcode}|{dir}|{sid}";
        }

        if (entry.Eio == "error")
        {
            return $"unreadable|{dir}|{sid}";
        }

        if (entry.Eio != "message")
        {
            var data = entry.EioData == null ? "null" : entry.Eio == "open" ? Parse(entry.EioData) : FactJson.Quote(entry.EioData);
            return $"{entry.Eio}|{dir}|{sid}|{data}";
        }

        var valid = entry.Valid != false;
        return entry.Sio switch
        {
            "connect" when dir == "s2c" && valid => $"opened|{sid}|{(entry.Args as JsonObject)?["sid"]?.GetValue<string>()}",
            "disconnect" when valid => $"closed|{dir}|{sid}",
            "event" => $"event|{dir}|{sid}|{entry.EventName}|{FactJson.Canonical(entry.Args)}|{entry.Ack}|{valid}",
            "ack" => $"ack|{dir}|{sid}|{FactJson.Canonical(entry.Args)}|{entry.Ack}|{valid}",
            "binary_event" when !valid => $"unreadable|{dir}|{sid}",
            _ => $"{entry.Sio}|{dir}|{sid}|{FactJson.Canonical(entry.Args)}|{valid}",
        };
    }

    /// <summary>事実の鍵（いままでの行にあたらない事実は null：WebSocket が閉じた事実）。</summary>
    public static string? FactKey(Fact fact)
    {
        static string Dir(MessageDirection d) => d == MessageDirection.ToApp ? "c2s" : "s2c";
        return fact switch
        {
            UnreadableFact u => $"unreadable|{(u.Direction is { } d ? Dir(d) : "-")}|{u.Connection}",
            ConnectionFact { Event: ConnectionEvent.Opened } c => $"opened|{c.Connection}|{c.AppId}",
            ConnectionFact { Event: ConnectionEvent.Closed } c when c.Reason?.Contains("DISCONNECT", StringComparison.Ordinal) == true => $"closed|{(c.Reason.Contains("利用者", StringComparison.Ordinal) ? "c2s" : "s2c")}|{c.Connection}",
            ConnectionFact => null,
            ControlFact => null,
            MessageFact { Channel: MessageChannel.Frame } m when m.Name?.StartsWith("ws_", StringComparison.Ordinal) == true => $"{m.Name}|{Dir(m.Direction)}|{m.Connection}",
            MessageFact { Channel: MessageChannel.Frame } m when m.Name is "open" or "close" or "ping" or "pong" or "upgrade" or "noop" => $"{m.Name}|{Dir(m.Direction)}|{m.Connection}|{FactJson.Canonical(m.Payload)}",
            MessageFact { Channel: MessageChannel.Event or MessageChannel.Request } m => $"event|{Dir(m.Direction)}|{m.Connection}|{m.Name}|{FactJson.Canonical(m.Payload)}|{m.Correlation}|{m.Valid}",
            MessageFact { Channel: MessageChannel.Response } m => $"ack|{Dir(m.Direction)}|{m.Connection}|{FactJson.Canonical(m.Payload)}|{m.Correlation}|{m.Valid}",
            MessageFact m => $"{m.Name}|{Dir(m.Direction)}|{m.Connection}|{FactJson.Canonical(m.Payload)}|{m.Valid}",
            _ => null,
        };
    }

    private static string Parse(string text)
    {
        try
        {
            return FactJson.Canonical(JsonNode.Parse(text));
        }
        catch (System.Text.Json.JsonException)
        {
            return FactJson.Quote(text);
        }
    }
}
