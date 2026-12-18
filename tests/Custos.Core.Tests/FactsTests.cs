using System.Text.Json.Nodes;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Util;

namespace Custos.Core.Tests;

/// <summary>事実の形と正規化（アダプタ適合キットの作業指示書 第4.2節、タスク2の1）。</summary>
public sealed class FactsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1.0, "1")]
    [InlineData(-0.0, "0")]
    [InlineData(0.5, "0.5")]
    [InlineData(123456789012345680000.0, "123456789012345680000")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1.5e-7, "1.5e-7")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(-12.25, "-12.25")]
    [InlineData(9007199254740993.0, "9007199254740992")]
    [InlineData(1e300, "1e+300")]
    [InlineData(5e-324, "5e-324")]
    public void NumbersAreWrittenLikeEcmaScript(double value, string expected)
    {
        Assert.Equal(expected, FactJson.Number(value));
    }

    [Fact]
    public void KeysAreSortedAndWhitespaceRemoved()
    {
        var node = JsonNode.Parse("""{ "b": 1, "a": { "y": [1, 2.0, "x"], "x": null }, "A": true }""");
        Assert.Equal("""{"A":true,"a":{"x":null,"y":[1,2,"x"]},"b":1}""", FactJson.Canonical(node));
    }

    [Fact]
    public void StringsAreEscapedLikeJsonStringify()
    {
        Assert.Equal("\"a\\\"b\\\\c\\n\\u0001\"", FactJson.Quote("a\"b\\c\n\u0001"));
        Assert.Equal("\"あ/<>\"", FactJson.Quote("あ/<>"));
        Assert.Equal("\"\\ud800\"", FactJson.Quote("\ud800"));
        Assert.Equal("\"😀\"", FactJson.Quote("😀"));
    }

    [Fact]
    public void SameMeansEqualAfterNormalization()
    {
        Assert.True(FactJson.Same(JsonNode.Parse("""{"a":1.0,"b":[true]}"""), JsonNode.Parse("""{ "b": [true], "a": 1 }""")));
        Assert.False(FactJson.Same(JsonNode.Parse("""[1,2]"""), JsonNode.Parse("""[2,1]""")));
    }

    [Fact]
    public void LargePayloadsKeepOnlySizeAndHash()
    {
        var small = FactJson.Payload(JsonNode.Parse("""["x"]"""));
        Assert.NotNull(small.Payload);
        Assert.Equal(5, small.Size);
        Assert.Equal(Hashing.Sha256Hex("[\"x\"]"), small.Sha256);

        var large = FactJson.Payload(new JsonArray(JsonValue.Create(new string('a', FactJson.MaxInlineBytes))));
        Assert.Null(large.Payload);
        Assert.Equal(FactJson.MaxInlineBytes + 4, large.Size);
    }

    [Fact]
    public void OriginMustBeAValidRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FactOrigin(RawStreams.Traffic, 5, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FactOrigin(RawStreams.Traffic, 0, 1));
        var origin = new FactOrigin(RawStreams.Traffic, 3, 5);
        Assert.True(origin.Covers(RawStreams.Traffic, 4));
        Assert.False(origin.Covers(RawStreams.Control, 4));
        Assert.Equal("traffic#3-5", origin.ToString());
        Assert.Equal("traffic#7", FactOrigin.At(RawStreams.Traffic, 7).ToString());
    }

    [Fact]
    public void EveryKindRoundTripsThroughJsonLines()
    {
        var (payload, size, sha) = FactJson.Payload(JsonNode.Parse("""[{"choice":3}]"""));
        Fact[] facts =
        [
            new ConnectionFact { Seq = 1, At = At, Origin = FactOrigin.At(RawStreams.Traffic, 2), Connection = "sid-1", Event = ConnectionEvent.Opened, User = "alice", AppId = "sock-1", Transport = "websocket" },
            new MessageFact { Seq = 2, At = At, Origin = new FactOrigin(RawStreams.Traffic, 3, 4), Direction = MessageDirection.ToApp, Connection = "sid-1", User = "alice", Channel = MessageChannel.Request, Name = "playerChoice", Payload = payload, PayloadSize = size, PayloadSha256 = sha, Correlation = "7", Binary = false, Keepalive = false, Meta = new Dictionary<string, string> { ["nsp"] = "/" } },
            new StateFact { Seq = 3, At = At, Origin = FactOrigin.At(RawStreams.Traffic, 5), Key = "view.my_hands", Entity = "sock-1", User = "alice", Value = JsonNode.Parse("[1,2]"), Source = "message" },
            new LogFact { Seq = 4, At = At, Origin = FactOrigin.At(RawStreams.AppOutput, 1), Event = LogEvent.Exit, ExitCode = 1, Reason = "crash" },
            new ControlFact { Seq = 5, At = At, Origin = FactOrigin.At(RawStreams.Control, 1), Action = ControlAction.Reset, Ok = true, StateMatched = true, StateHash = "abc" },
            new UnreadableFact { Seq = 6, At = At, Origin = FactOrigin.At(RawStreams.Traffic, 6), Reason = "permessage-deflate", Direction = MessageDirection.FromApp, Connection = "sid-1", Bytes = 10, Excerpt = "eA==" },
        ];

        foreach (var fact in facts)
        {
            var line = FactLog.Serialize(fact);
            Assert.DoesNotContain('\n', line);
            var back = FactLog.Deserialize(line);
            Assert.Equal(fact.GetType(), back.GetType());
            Assert.Equal(fact.Kind, back.Kind);
            Assert.Equal(line, FactLog.Serialize(back));
        }

        Assert.Contains("\"kind\":\"message\"", FactLog.Serialize(facts[1]), StringComparison.Ordinal);
        Assert.Contains("\"direction\":\"to_app\"", FactLog.Serialize(facts[1]), StringComparison.Ordinal);
    }

    [Fact]
    public void LogRequiresContiguousSequenceNumbers()
    {
        var dir = Path.Combine(Path.GetTempPath(), "custos-facts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new FactLog(Path.Combine(dir, "facts.jsonl"));
            Assert.Equal(0, log.LastSeq);
            log.Append([Log(1), Log(2)]);
            Assert.Equal(2, log.LastSeq);
            Assert.Throws<CustosException>(() => log.Append([Log(4)]));
            Assert.Throws<CustosException>(() => log.Append([Log(2)]));
            log.Append([Log(3)]);
            Assert.Equal([2L, 3L], log.Since(1).Select(f => f.Seq));

            // 書きかけの最後の行は読まない
            File.AppendAllText(log.Path, "{\"kind\":\"log\",\"seq\":4");
            Assert.Equal(3, new FactLog(log.Path).ReadAll().Count);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void QueriesSelectByRawSequence()
    {
        var facts = new Fact[]
        {
            Message(1, 10, "a"), Message(2, 11, "b"), new ConnectionFact { Seq = 3, At = At, Origin = FactOrigin.At(RawStreams.Traffic, 12), Connection = "s", Event = ConnectionEvent.Opened, AppId = "app-s" }, Log(4),
        };
        Assert.Equal([2L, 3L, 4L], facts.AfterRaw(10).Select(f => f.Seq));
        Assert.Equal([2L], facts.WithinRaw(10, 11).Select(f => f.Seq));
        Assert.Equal("app-s", facts.AppIds()["s"]);
        Assert.True(facts.Messages().First().IsNamed());
    }

    [Fact]
    public void DeclarationAnswersCapabilities()
    {
        var declaration = new DriverDeclaration(
            "web-socketio",
            "1.0.0",
            DriverDeclaration.CurrentProtocolVersion,
            [new DriverCapability(DriverCapabilities.FactsMessage, 1), new DriverCapability(DriverCapabilities.ControlSettle, 2)],
            new DriverDeployment(null, null, null, ["/socket.io/"], ["/__verify/"]));
        Assert.True(declaration.Has(DriverCapabilities.ControlSettle));
        Assert.False(declaration.Has(DriverCapabilities.ControlClock));
        Assert.Equal(2, declaration.VersionOf(DriverCapabilities.ControlSettle));
        Assert.Null(declaration.VersionOf(DriverCapabilities.ControlSeed));
        Assert.Contains(DriverCapabilities.OpsRaw, DriverCapabilities.All);
    }

    private static LogFact Log(long seq) =>
        new() { Seq = seq, At = At, Origin = FactOrigin.At(RawStreams.AppOutput, seq), Event = LogEvent.Output, Stream = "stdout", Text = "line " + seq };

    private static MessageFact Message(long seq, long raw, string name)
    {
        var (payload, size, sha) = FactJson.Payload(new JsonArray());
        return new MessageFact { Seq = seq, At = At, Origin = FactOrigin.At(RawStreams.Traffic, raw), Direction = MessageDirection.FromApp, Connection = "s", Channel = MessageChannel.Event, Name = name, Payload = payload, PayloadSize = size, PayloadSha256 = sha };
    }
}
