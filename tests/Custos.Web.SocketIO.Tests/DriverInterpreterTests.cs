using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Drivers.WebSocketIO;
using Custos.Drivers.WebSocketIO.Wire;
using Custos.Web.SocketIO.Adapter;
using Custos.Web.Wire;

namespace Custos.Web.SocketIO.Tests;

/// <summary>
/// web-socketio のドライバの事実づくり（アダプタ適合キットの作業指示書 タスク3）。
/// いままで記録用のプロキシの中で行っていた読み解き（RecordDecoder → events.jsonl）と、新しい変換器（raw.jsonl → 事実）に、
/// 同じ通信を与え、eio と ws の行1つ（添付待ちを除く）に事実1つが対応することを確かめる。
/// </summary>
public sealed class DriverInterpreterTests
{
    [Fact]
    public void FactsCorrespondOneToOneWithTheLegacyRecords()
    {
        var traffic = Scenario();
        var interpreter = new SocketIOInterpreter(["/socket.io/"], appId => appId == "sock-a" ? "alice" : null);
        var facts = traffic.Raw.SelectMany(interpreter.Feed).ToList();

        var result = FactsComparison.Compare(traffic.Legacy, facts);
        Assert.True(result.Same, "事実にない行：" + string.Join(" / ", result.Missing) + "　記録にない事実：" + string.Join(" / ", result.Extra));
        Assert.True(result.Legacy >= 25, $"比べた行が少なすぎる：{result.Legacy}");

        // 通し番号は1から欠けなく続く
        Assert.Equal(Enumerable.Range(1, facts.Count).Select(i => (long)i), facts.Select(f => f.Seq));
    }

    [Fact]
    public void TheClientScriptUnderTheProtocolPathIsNotReadAsPolling()
    {
        // プロトコルの経路の下に置かれたクライアントのスクリプトは、Engine.IO の要求（EIO の付いたもの）ではない
        var interpreter = new SocketIOInterpreter(["/socket.io/"], _ => null);
        var at = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture);
        var script = Encoding.UTF8.GetBytes("/*! Socket.IO v4.8.1 */!function(t,e){\"object\"==typeof exports}(this,function(){});");
        var records = new[]
        {
            new WebRawRecord { Seq = 1, Ts = at, Type = RawRecordTypes.ConnOpen, Conn = 1, Client = "172.18.0.5" },
            new WebRawRecord { Seq = 2, Ts = at, Type = RawRecordTypes.HttpRequest, Conn = 1, Client = "172.18.0.5", Method = "GET", Target = "/socket.io/socket.io.js" },
            new WebRawRecord { Seq = 3, Ts = at, Type = RawRecordTypes.HttpResponse, Conn = 1, Client = "172.18.0.5", Status = 200, RequestSeq = 2, BodyB64 = Convert.ToBase64String(script), BodyKept = true },
        };
        var facts = records.SelectMany(interpreter.Feed).ToList();
        Assert.DoesNotContain(facts, f => f is UnreadableFact);
        Assert.DoesNotContain(facts, f => f is MessageFact);
    }

    [Fact]
    public void FactsCarryUsersTransportsAndOrigins()
    {
        var traffic = Scenario();
        var interpreter = new SocketIOInterpreter(["/socket.io/"], appId => appId == "sock-a" ? "alice" : null);
        var facts = traffic.Raw.SelectMany(interpreter.Feed).ToList();

        // サーバーの CONNECT は接続が開いた事実（socket.id と利用者）
        var opened = facts.OfType<ConnectionFact>().Single(c => c.Event == ConnectionEvent.Opened && c.AppId == "sock-a");
        Assert.Equal("S1", opened.Connection);
        Assert.Equal("alice", opened.User);
        Assert.Equal("sock-a", interpreter.AppIds["S1"]);
        Assert.Equal("sock-b", interpreter.AppIds["S2"]);

        // 確認応答を求めるイベントは Request、確認応答は Response で、番号で対応づく
        var request = facts.OfType<MessageFact>().Single(m => m.Name == "registPlayer");
        Assert.Equal(MessageChannel.Request, request.Channel);
        Assert.Equal(MessageDirection.ToApp, request.Direction);
        Assert.Equal("alice", request.User);
        Assert.Equal("polling", request.Transport);
        Assert.Equal("0", request.Correlation);
        var response = facts.OfType<MessageFact>().Single(m => m.Channel == MessageChannel.Response && m.Correlation == "0");
        Assert.Equal("""[{"playerId":"sock-a","reconnectToken":"0001"}]""", FactJson.Canonical(response.Payload));

        // ポーリングの c2s は、要求と応答の範囲が出どころ
        Assert.True(request.Origin.Last > request.Origin.First);

        // 生存確認
        Assert.Contains(facts.OfType<MessageFact>(), m => m.Name == "ping" && m.Keepalive && m.Channel == MessageChannel.Frame);
        Assert.Contains(facts.OfType<MessageFact>(), m => m.Name == "ws_ping" && m.Keepalive);

        // バイナリの添付は、待ち始めた単位から完成した単位までの範囲が出どころ
        var upload = facts.OfType<MessageFact>().Single(m => m.Name == "upload");
        Assert.True(upload.Binary);
        Assert.Equal("websocket", upload.Transport);
        Assert.True(upload.Origin.Last > upload.Origin.First);
        Assert.Contains("_binary_b64", FactJson.Canonical(upload.Payload), StringComparison.Ordinal);

        // 決まりに合わない形は Valid=false、解けないものは読めなかったもの
        Assert.Contains(facts.OfType<MessageFact>(), m => !m.Valid && m.Error != null);
        Assert.Contains(facts.OfType<UnreadableFact>(), u => u.Reason.Contains("permessage-deflate", StringComparison.Ordinal));
        Assert.Contains(facts.OfType<UnreadableFact>(), u => u.Reason.Contains("binary", StringComparison.OrdinalIgnoreCase));

        // WebSocket が閉じたら、閉じた事実
        Assert.Contains(facts.OfType<ConnectionFact>(), c => c.Event == ConnectionEvent.Closed && c.Connection == "S1" && c.Transport == "websocket");

        // 受け付けられなかった本文（400）と、プロトコルの経路でない通信は、事実にしない
        Assert.DoesNotContain(facts.OfType<MessageFact>(), m => m.Name == "rejected");
    }

    [Fact]
    public async Task DriverReadsStateLikeTheLegacyStore()
    {
        var traffic = Scenario();
        var dir = Path.Combine(Path.GetTempPath(), "custos-driver-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);

            // いままでの読み方：events.jsonl を LegacyRecordStore.LatestBySocket で読む
            var seq = 0L;
            File.WriteAllLines(Path.Combine(dir, "events.jsonl"), traffic.Legacy.Select(e =>
            {
                e.Seq = ++seq;
                return RecordJson.Serialize(e);
            }));
            var legacy = new LegacyRecordStore(dir).LatestBySocket(["yourTurn", "anotherTurn"], "$.now");

            // ドライバが開いた接続の利用者（OpenAsync で覚えるもの）
            Directory.CreateDirectory(Path.Combine(dir, "driver"));
            File.WriteAllText(Path.Combine(dir, "driver", "users.jsonl"), "{\"app_id\":\"sock-a\",\"user\":\"alice\",\"via\":\"honest\"}\n");
            await using var driver = new WebSocketIODriver(Context(traffic, dir));
            var states = driver.ReadState(new CommunicationStateKey("view.now", ["yourTurn", "anotherTurn"], "$.now"), 0);
            Assert.Equal(legacy.Keys.Order(StringComparer.Ordinal), states.Select(s => s.Entity ?? string.Empty).Order(StringComparer.Ordinal));
            foreach (var state in states)
            {
                Assert.Equal(FactJson.Canonical(legacy[state.Entity ?? string.Empty]), FactJson.Canonical(state.Value));
                Assert.Equal("message", state.Source);
            }

            Assert.Equal("alice", states.Single(s => s.Entity == "sock-a").User);
            Assert.NotEmpty(driver.Facts(0));
            Assert.Empty(driver.Facts(driver.Facts(0)[^1].Seq));
            Assert.True(driver.Declaration.Has(DriverCapabilities.OpsRaw));
            Assert.False(driver.Declaration.Has(DriverCapabilities.ControlClock));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task InputsThatCannotBeExpressedAreNotSendable()
    {
        var traffic = Scenario();
        var dir = Path.Combine(Path.GetTempPath(), "custos-driver-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var driver = new WebSocketIODriver(Context(traffic, dir));
            var user = new DriverUser("alice");
            var notArray = await driver.SendAsync(user, new DriverInput(MessageChannel.Event, "ready", JsonNode.Parse("""{"roomId":"r"}""")), TestContext.Current.CancellationToken);
            Assert.Equal(SendStatus.NotSendable, notArray.Status);
            var noName = await driver.SendAsync(user, new DriverInput(MessageChannel.Event, null, new JsonArray()), TestContext.Current.CancellationToken);
            Assert.Equal(SendStatus.NotSendable, noName.Status);
            var response = await driver.SendAsync(user, new DriverInput(MessageChannel.Response, "x", new JsonArray()), TestContext.Current.CancellationToken);
            Assert.Equal(SendStatus.NotSendable, response.Status);
            await Assert.ThrowsAsync<Custos.Core.Util.CustosException>(() => driver.ClockAsync(new ClockCommand("freeze"), TestContext.Current.CancellationToken));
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
    public async Task ActivityIgnoresLongPollsAndForgetsRequestsOfClosedConnections()
    {
        var traffic = new Traffic();
        var dir = Path.Combine(Path.GetTempPath(), "custos-driver-" + Guid.NewGuid().ToString("N"));
        try
        {
            var conn = traffic.Open("c1");
            traffic.Get(conn, "/socket.io/?EIO=4&transport=polling", "0{\"sid\":\"s1\",\"upgrades\":[\"websocket\"],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}");

            // 答えを待つのが普通の長いポーリングは、答えの返っていない要求に数えない
            traffic.Request(conn, "GET", "/socket.io/?EIO=4&transport=polling&sid=s1");
            await using (var driver = new WebSocketIODriver(Context(traffic, dir)))
            {
                Assert.Equal(0, driver.Activity().OpenRequests);
                Assert.NotEqual(DateTimeOffset.MinValue, driver.Activity().LastActivity);
            }

            // ふつうの要求は、答えが返るまで数える。答えを返さずに接続が閉じたら、もう数えない（記録用のプロキシの後始末と同じ）
            var other = traffic.Open("c2");
            traffic.Request(other, "GET", "/api/rooms");
            await using (var driver = new WebSocketIODriver(Context(traffic, dir)))
            {
                Assert.Equal(1, driver.Activity().OpenRequests);
            }

            traffic.Close(other, "reset");
            await using (var driver = new WebSocketIODriver(Context(traffic, dir)))
            {
                Assert.Equal(0, driver.Activity().OpenRequests);
            }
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
    public async Task ObservedMessagesFromFactsMatchTheLegacyReader()
    {
        var traffic = Scenario();
        var dir = Path.Combine(Path.GetTempPath(), "custos-driver-" + Guid.NewGuid().ToString("N"));
        try
        {
            // いままでの読み方：events.jsonl の行の番号の範囲（はじめから最後まで）
            Directory.CreateDirectory(dir);
            var seq = 0L;
            File.WriteAllLines(Path.Combine(dir, "events.jsonl"), traffic.Legacy.Select(e =>
            {
                e.Seq = ++seq;
                return RecordJson.Serialize(e);
            }));
            var legacyObservation = new Custos.Core.Onboarding.Observation("o", "test", null, "s", dir, 1, seq, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0, null);
            var legacy = Adapter.WebOnboarding.ReadMessages(legacyObservation);

            // 新しい読み方：事実の、生の記録の通し番号の範囲（はじめから最後まで）
            await using var driver = new WebSocketIODriver(Context(traffic, dir));
            var fromFacts = Custos.Verification.Onboarding.ObservedMessages.FromFacts(driver.Facts(0), 1, traffic.Raw[^1].Seq);

            static string Key(Custos.Core.Onboarding.ObservedMessage m) => $"{m.Dir} {m.Kind} {m.Event} {m.Party} {FactJson.Canonical(m.Payload)}";
            Assert.NotEmpty(legacy);
            Assert.Contains(legacy, m => m.Kind == "ack");
            Assert.Equal(legacy.Select(Key), fromFacts.Select(Key));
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
    public async Task EvidenceRowsFromFactsMatchTheLegacyRows()
    {
        var traffic = Scenario();
        var dir = Path.Combine(Path.GetTempPath(), "custos-driver-" + Guid.NewGuid().ToString("N"));
        try
        {
            // いままでの選び方：Socket.IO の event と ack の行。接続には、初めて出た順に番号を付ける
            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            var legacy = traffic.Legacy.Where(e => e.Kind == "eio" && e.Sio is "event" or "ack").Select(e =>
            {
                var sid = e.Sid ?? "-";
                if (!names.TryGetValue(sid, out var number))
                {
                    number = names.Count + 1;
                    names[sid] = number;
                }

                var direction = e.Dir == "c2s" ? "→サーバー" : "←サーバー";
                var name = e.Sio == "ack" ? "（確認応答）" : e.EventName ?? "?";
                return $"接続{number} {direction} {name} {FactJson.Canonical(e.Args)}";
            }).ToList();

            await using var driver = new WebSocketIODriver(Context(traffic, dir));
            var text = Custos.Verification.Calibration.EvidenceText.Build(driver.Facts(0), 0, null, 1_000_000);
            var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => string.Join(' ', line.Split(' ').Skip(2))).ToList();
            Assert.NotEmpty(legacy);
            Assert.Equal(legacy, rows);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    internal static DriverContext Context(Traffic traffic, string dir) => new(
        new ListRawRecords(traffic.Raw),
        new NoAgents(),
        new NoManagement(),
        Path.Combine(dir, "driver"),
        new DriverSettings(new Uri("http://play.example.com:8080/"), "/socket.io/", 3000, TestApi: false, new Dictionary<string, string>()),
        _ => { });

    /// <summary>
    /// 記録用のプロキシと同じ順に、生の記録（新しい形）と、いままでの読み解きの行（RecordDecoder）を作る。
    /// </summary>
    internal static Traffic Scenario()
    {
        var t = new Traffic();
        const string Polling = "/socket.io/?EIO=4&transport=polling";

        // 1. ポーリングの握手（sid はまだない）と、名前空間の接続
        var c1 = t.Open("10.0.0.2");
        t.Get(c1, Polling + "&t=1", "0{\"sid\":\"S1\",\"upgrades\":[\"websocket\"],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}");
        t.Post(c1, Polling + "&sid=S1", "40");
        t.Get(c1, Polling + "&sid=S1", "40{\"sid\":\"sock-a\"}");

        // 2. 確認応答を求めるイベント、確認応答とイベントと ping が1つの本文に入った応答、pong
        t.Post(c1, Polling + "&sid=S1", "420[\"registPlayer\",{\"name\":\"alice\"}]");
        t.Get(c1, Polling + "&sid=S1", "430[{\"playerId\":\"sock-a\",\"reconnectToken\":\"0001\"}]\u001e42[\"yourTurn\",{\"now\":{\"turn\":1,\"hand\":[1,2.0,3]}}]\u001e2");
        t.Post(c1, Polling + "&sid=S1", "3");

        // 3. 受け付けられなかった本文（400）と、プロトコルの経路でない通信
        t.Post(c1, Polling + "&sid=S1", "42[\"rejected\"]", status: 400);
        t.Plain(c1, "GET", "/", "<html></html>");

        // 4. WebSocket への切り替え（sid はクエリから）
        var c2 = t.Open("10.0.0.2");
        t.Upgrade(c2, "/socket.io/?EIO=4&transport=websocket&sid=S1");
        t.Ws(c2, "c2s", "2probe");
        t.Ws(c2, "s2c", "3probe");
        t.Ws(c2, "c2s", "5");
        t.Ws(c2, "s2c", "42[\"anotherTurn\",{\"now\":{\"turn\":2}}]");
        t.Ws(c2, "c2s", "451-[\"upload\",{\"_placeholder\":true,\"num\":0}]");
        t.WsBinary(c2, "c2s", [1, 2, 3]);
        t.Ws(c2, "c2s", "42{\"a\":1}");
        t.Ws(c2, "c2s", "49");
        t.Ws(c2, "c2s", "9xyz");
        t.WsBinary(c2, "c2s", [9, 9]);
        t.WsCompressed(c2, "s2c", [120, 156]);
        t.WsControl(c2, "s2c", 9);
        t.Ws(c2, "s2c", "41");
        t.Close(c2, "websocket closed");

        // 5. WebSocket だけの接続（sid は open のパケットから知る）
        var c3 = t.Open("10.0.0.3");
        t.Upgrade(c3, "/socket.io/?EIO=4&transport=websocket");
        t.Ws(c3, "s2c", "0{\"sid\":\"S2\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}");
        t.Ws(c3, "c2s", "40");
        t.Ws(c3, "s2c", "40{\"sid\":\"sock-b\"}");
        t.Ws(c3, "s2c", "42[\"yourTurn\",{\"now\":{\"turn\":3}}]");
        t.Ws(c3, "c2s", "421[\"showRooms\",{}]");
        t.Ws(c3, "s2c", "431[{\"rooms\":[]}]");
        t.Close(c3, "websocket closed");
        return t;
    }

    /// <summary>生の記録と、いままでの読み解きの行を並べて作る。</summary>
    internal sealed class Traffic
    {
        private readonly RecordDecoder _decoder = new();
        private readonly Dictionary<long, (string Client, string? Sid)> _ws = [];
        private long _conn;
        private long _raw;

        public List<WebRawRecord> Raw { get; } = [];

        public List<RecordEntry> Legacy { get; } = [];

        public long Open(string client)
        {
            var conn = ++_conn;
            Add(new WebRawRecord { Type = RawRecordTypes.ConnOpen, Conn = conn, Client = client });
            return conn;
        }

        public void Get(long conn, string target, string body, int status = 200)
        {
            var request = Add(new WebRawRecord { Type = RawRecordTypes.HttpRequest, Conn = conn, Client = Client(conn), Method = "GET", Target = target, BodyKept = true, BodySize = 0 });
            var bytes = Encoding.UTF8.GetBytes(body);
            Add(new WebRawRecord { Type = RawRecordTypes.HttpResponse, Conn = conn, Client = Client(conn), Method = "GET", Target = target, Status = status, RequestSeq = request, BodyKept = true, BodyB64 = Convert.ToBase64String(bytes), BodySize = bytes.Length });
            if (status is >= 200 and < 300)
            {
                Legacy.AddRange(_decoder.DecodePolling(conn, Client(conn), HttpTarget.Query(target, "sid"), "s2c", body));
            }
        }

        public void Post(long conn, string target, string body, int status = 200)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var request = Add(new WebRawRecord { Type = RawRecordTypes.HttpRequest, Conn = conn, Client = Client(conn), Method = "POST", Target = target, BodyKept = true, BodyB64 = Convert.ToBase64String(bytes), BodySize = bytes.Length });
            if (status is >= 200 and < 300)
            {
                Legacy.AddRange(_decoder.DecodePolling(conn, Client(conn), HttpTarget.Query(target, "sid"), "c2s", body));
            }

            Add(new WebRawRecord { Type = RawRecordTypes.HttpResponse, Conn = conn, Client = Client(conn), Method = "POST", Target = target, Status = status, RequestSeq = request, BodyKept = true, BodyB64 = Convert.ToBase64String("ok"u8.ToArray()), BodySize = 2 });
        }

        /// <summary>答えのまだ返っていない要求。</summary>
        public void Request(long conn, string method, string target) =>
            Add(new WebRawRecord { Type = RawRecordTypes.HttpRequest, Conn = conn, Client = Client(conn), Method = method, Target = target, BodyKept = true, BodySize = 0 });

        public void Plain(long conn, string method, string target, string body)
        {
            var request = Add(new WebRawRecord { Type = RawRecordTypes.HttpRequest, Conn = conn, Client = Client(conn), Method = method, Target = target, BodySize = 0 });
            Add(new WebRawRecord { Type = RawRecordTypes.HttpResponse, Conn = conn, Client = Client(conn), Method = method, Target = target, Status = 200, RequestSeq = request, BodySize = body.Length, BodySha256 = "x" });
        }

        public void Upgrade(long conn, string target)
        {
            var request = Add(new WebRawRecord { Type = RawRecordTypes.HttpRequest, Conn = conn, Client = Client(conn), Method = "GET", Target = target, BodyKept = true, BodySize = 0 });
            Add(new WebRawRecord { Type = RawRecordTypes.HttpResponse, Conn = conn, Client = Client(conn), Method = "GET", Target = target, Status = 101, RequestSeq = request });
            _ws[conn] = (Client(conn), HttpTarget.Query(target, "sid"));
        }

        public void Ws(long conn, string dir, string text) => Message(conn, dir, new WebSocketMessage(1, Encoding.UTF8.GetBytes(text), false));

        public void WsBinary(long conn, string dir, byte[] data) => Message(conn, dir, new WebSocketMessage(2, data, false));

        public void WsCompressed(long conn, string dir, byte[] data) => Message(conn, dir, new WebSocketMessage(1, data, true));

        public void WsControl(long conn, string dir, int opcode) => Message(conn, dir, new WebSocketMessage(opcode, [], false));

        public void Close(long conn, string reason)
        {
            if (_ws.Remove(conn, out var state) && state.Sid is { } sid)
            {
                _decoder.Forget(sid);
            }

            Add(new WebRawRecord { Type = RawRecordTypes.ConnClose, Conn = conn, Client = Client(conn), Reason = reason });
        }

        private void Message(long conn, string dir, WebSocketMessage message)
        {
            var (client, sid) = _ws[conn];

            // 記録用のプロキシと同じ：読み解いてから、sid がまだなければ open の行から知る
            var entries = _decoder.DecodeWebSocket(conn, client, sid, dir, message);
            if (sid == null)
            {
                foreach (var entry in entries.Where(e => e.Eio == "open" && e.EioData != null))
                {
                    sid = RecordDecoder.SidFromOpen(new EngineIoPacket(EngineIoPacketType.Open, entry.EioData, null));
                    entry.Sid = sid;
                    _ws[conn] = (client, sid);
                }
            }

            Legacy.AddRange(entries);
            Add(new WebRawRecord { Type = RawRecordTypes.WsMessage, Conn = conn, Client = client, Dir = dir, Opcode = message.Kind, Compressed = message.Compressed ? true : null, BodyKept = true, BodyB64 = Convert.ToBase64String(message.Payload), BodySize = message.Payload.Length });
        }

        private string Client(long conn) => Raw.LastOrDefault(r => r.Conn == conn && r.Type == RawRecordTypes.ConnOpen)?.Client ?? "-";

        private long Add(WebRawRecord record)
        {
            record.Seq = ++_raw;
            record.Ts = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(_raw);
            Raw.Add(record);
            return record.Seq;
        }
    }

    internal sealed class ListRawRecords(IReadOnlyList<WebRawRecord> records) : IRawRecords
    {
        public long LastSeq(string stream) => stream == RawStreams.Traffic && records.Count > 0 ? records[^1].Seq : 0;

        public IReadOnlyList<RawRecord> Read(string stream, long since) =>
            stream != RawStreams.Traffic ? [] : records.Where(r => r.Seq > since).Select(r => new RawRecord(stream, r.Seq, r.Ts, WebRawJson.ToNode(r))).ToList();
    }

    internal sealed class NoAgents : IUserAgents
    {
        public Task<JsonNode?> CallAsync(string via, string method, JsonObject parameters, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("このテストでは部品を呼ばない：" + method);
    }

    internal sealed class NoManagement : IManagementChannel
    {
        public Task<ManagementResponse> RequestAsync(ManagementPort port, string method, string path, JsonObject? body, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("このテストでは管理側から呼ばない：" + path);
    }
}
