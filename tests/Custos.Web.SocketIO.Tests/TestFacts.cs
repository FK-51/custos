using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Facts;

namespace Custos.Web.SocketIO.Tests;

/// <summary>テストで使う事実を作る（生の通信の通し番号は事実の通し番号と同じにする）。</summary>
internal static class TestFacts
{
    /// <summary>送受信の事実。payload は JSON の文字列。</summary>
    public static MessageFact Message(long seq, string at, string connection, MessageDirection direction, MessageChannel channel, string? name, string payload)
    {
        var (inline, size, sha) = FactJson.Payload(JsonNode.Parse(payload));
        return new MessageFact
        {
            Seq = seq,
            At = DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            Origin = new FactOrigin(RawStreams.Traffic, seq, seq),
            Direction = direction,
            Connection = connection,
            Channel = channel,
            Name = name,
            Payload = inline,
            PayloadSize = size,
            PayloadSha256 = sha,
        };
    }

    /// <summary>接続が開いた事実。</summary>
    public static ConnectionFact Opened(long seq, string connection, string? appId = null, string? user = null) => new()
    {
        Seq = seq,
        At = DateTimeOffset.UnixEpoch,
        Origin = new FactOrigin(RawStreams.Traffic, seq, seq),
        Connection = connection,
        Event = ConnectionEvent.Opened,
        AppId = appId,
        User = user,
    };
}
