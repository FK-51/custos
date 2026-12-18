using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Facts;
using Custos.Drivers.WebSocketIO.Wire;
using Custos.Web.Wire;

namespace Custos.Drivers.WebSocketIO;

/// <summary>
/// 基盤の生の記録（raw.jsonl）を、Engine.IO と Socket.IO に解いて事実にする（アダプタ適合キットの作業指示書 タスク3の2、3）。
/// いままで記録用のプロキシの中で行っていた読み解き（RecordDecoder。events.jsonl の eio と ws の行）と同じ規則で解き、
/// その行1つ（バイナリの添付待ちの行を除く）に、事実1つが対応するようにする。
/// - ポーリング：アプリが 2xx で受け付けた POST の本文（c2s）と、2xx の GET の応答の本文（s2c）を解く。
/// - WebSocket：プロトコルの経路で 101 に切り替わった接続のメッセージを解く。sid は切り替えの要求のクエリか、open のパケットから知る。
/// - 生存確認（ping、pong、noop）は Keepalive の Frame、Engine.IO のほかの種類と Socket.IO の connect（c2s）・connect_error は Frame。
/// - サーバーからの CONNECT は、接続が開いた事実（AppId に socket.id）、DISCONNECT は閉じた事実。
/// - イベントは Event（確認応答の番号があれば Request）、確認応答は Response。添付があれば Binary。
/// - 解けないもの（Engine.IO の壊れたパケット、圧縮されたメッセージ、添付の途中でないバイナリ）は、読めなかったものにする。
/// </summary>
public sealed class SocketIOInterpreter
{
    private const int ExcerptLength = 200;
    private readonly IReadOnlyList<string> _protocolBases;
    private readonly Func<string, string?> _userOfAppId;
    private readonly Dictionary<long, WebRawRecord> _requests = [];
    private readonly Dictionary<long, Connection> _connections = [];
    private readonly Dictionary<(string Sid, string Dir), (SocketIoStreamDecoder Decoder, long? PendingSince)> _decoders = [];
    private readonly Dictionary<string, string> _appIds = new(StringComparer.Ordinal);
    private long _seq;
    private long _lastRaw;

    /// <summary>
    /// 作る。protocolPaths はプロトコルの経路（Socket.IO なら /socket.io/。末尾の / を外したものとその下の両方を含める）。
    /// userOfAppId は、アプリが付けた識別子（socket.id）から利用者の名前を引く（ドライバが開いた接続だけ分かる）。
    /// </summary>
    public SocketIOInterpreter(IReadOnlyList<string> protocolPaths, Func<string, string?> userOfAppId)
    {
        ArgumentNullException.ThrowIfNull(protocolPaths);
        ArgumentNullException.ThrowIfNull(userOfAppId);
        _protocolBases = protocolPaths.Select(p => p.TrimEnd('/')).ToList();
        _userOfAppId = userOfAppId;
    }

    /// <summary>最後に振った事実の通し番号。</summary>
    public long LastSeq => _seq;

    /// <summary>生の通信から作るのでない事実（制御の結果）のために、次の通し番号を払い出す。</summary>
    public long Allocate() => ++_seq;

    /// <summary>最後に読んだ生の記録の通し番号。</summary>
    public long LastRawSeq => _lastRaw;

    /// <summary>Engine.IO の sid から、アプリが付けた socket.id（サーバーが送った CONNECT から。最後のもの）。</summary>
    public IReadOnlyDictionary<string, string> AppIds => _appIds;

    /// <summary>生の記録を1単位渡し、できた事実を返す（通し番号を振ったもの）。順に渡すこと。</summary>
    public IReadOnlyList<Fact> Feed(WebRawRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _lastRaw = Math.Max(_lastRaw, record.Seq);
        switch (record.Type)
        {
            case RawRecordTypes.ConnOpen:
                _connections[record.Conn] = new Connection(record.Client);
                return [];
            case RawRecordTypes.HttpRequest:
                // プロトコルの経路の下でも、Engine.IO の要求（EIO の付いたもの）だけを読む。経路の下に置かれたクライアントのスクリプト
                // （/socket.io/socket.io.js）を Engine.IO として読んで「読めなかったもの」にしていた（アダプタの常時の自己検査で見つけた）
                if (record.Target != null && IsProtocolPath(record.Target) && HttpTarget.Query(record.Target, "EIO") != null)
                {
                    _requests[record.Seq] = record;
                }

                return [];
            case RawRecordTypes.HttpResponse:
                return OnResponse(record);
            case RawRecordTypes.WsMessage:
                return OnWebSocket(record);
            case RawRecordTypes.ConnClose:
                return OnClose(record);
            default:
                return [];
        }
    }

    /// <summary>プロトコルの経路か（/socket.io と、その下）。</summary>
    public bool IsProtocolPath(string target)
    {
        var path = HttpTarget.Path(target);
        return _protocolBases.Any(b => path == b || path.StartsWith(b + "/", StringComparison.Ordinal));
    }

    private Connection ConnectionOf(WebRawRecord record)
    {
        if (!_connections.TryGetValue(record.Conn, out var connection))
        {
            connection = new Connection(record.Client);
            _connections[record.Conn] = connection;
        }

        return connection;
    }

    private List<Fact> OnResponse(WebRawRecord response)
    {
        if (response.RequestSeq is not { } requestSeq || !_requests.Remove(requestSeq, out var request))
        {
            return [];
        }

        var target = request.Target ?? string.Empty;
        var sid = HttpTarget.Query(target, "sid");
        if (response.Status == 101)
        {
            var connection = ConnectionOf(response);
            connection.WebSocket = true;
            connection.Sid = sid;
            return [];
        }

        if (response.Status is not (>= 200 and < 300))
        {
            return [];
        }

        if (request.Method == "POST" && request.BodyKept == true)
        {
            var body = SafeBody(request);
            return body.Length == 0 ? [] : DecodePolling(request.Conn, request.Client, sid, "c2s", body, new FactOrigin(RawStreams.Traffic, request.Seq, response.Seq), response.Ts);
        }

        if (request.Method == "GET" && response.BodyKept == true)
        {
            var body = SafeBody(response);
            return body.Length == 0 ? [] : DecodePolling(response.Conn, response.Client, sid, "s2c", body, FactOrigin.At(RawStreams.Traffic, response.Seq), response.Ts);
        }

        return [];
    }

    private List<Fact> OnWebSocket(WebRawRecord record)
    {
        if (record.BodyKept != true)
        {
            return [];
        }

        var connection = ConnectionOf(record);
        var dir = record.Dir ?? "c2s";
        var origin = FactOrigin.At(RawStreams.Traffic, record.Seq);
        var payload = SafeBody(record);
        if (record.Compressed == true)
        {
            return [Unreadable(origin, record.Ts, dir, connection.Sid ?? ConnectionKey(record.Conn), "permessage-deflate で圧縮されたメッセージは読み解いていない", payload.Length, Convert.ToBase64String(payload))];
        }

        if (record.Opcode == "text")
        {
            var text = Encoding.UTF8.GetString(payload);
            return [.. DecodeEngineIo(record.Conn, connection, record.Client, "websocket", dir, EngineIo.DecodeText(text), text, origin, record.Ts)];
        }

        if (record.Opcode == "binary")
        {
            return [.. DecodeEngineIo(record.Conn, connection, record.Client, "websocket", dir, EngineIo.DecodeBinary(payload), null, origin, record.Ts)];
        }

        // WebSocket の制御のフレーム（close、ping、pong）。プロトコルのデータではないが、黙って捨てずに枠として残す
        var kind = record.Opcode ?? "unknown";
        return [Message(origin, record.Ts, dir, connection.Sid ?? ConnectionKey(record.Conn), record.Conn, record.Client, "websocket", MessageChannel.Frame, "ws_" + kind, null, null, valid: true, error: null, binary: false, keepalive: kind is "ping" or "pong", nsp: null)];
    }

    private List<Fact> OnClose(WebRawRecord record)
    {
        if (!_connections.Remove(record.Conn, out var connection) || !connection.WebSocket || connection.Sid is not { } sid)
        {
            return [];
        }

        // いままでの読み解きと同じく、WebSocket が終わったら、その sid の添付待ちの状態を捨てる
        _decoders.Remove((sid, "c2s"));
        _decoders.Remove((sid, "s2c"));
        var appId = _appIds.GetValueOrDefault(sid);
        return
        [
            new ConnectionFact
            {
                Seq = ++_seq,
                At = record.Ts,
                Origin = FactOrigin.At(RawStreams.Traffic, record.Seq),
                Connection = sid,
                Event = ConnectionEvent.Closed,
                User = appId == null ? null : _userOfAppId(appId),
                AppId = appId,
                Transport = "websocket",
                Reason = record.Reason ?? "transport closed",
            },
        ];
    }

    private List<Fact> DecodePolling(long conn, string client, string? sid, string dir, byte[] body, FactOrigin origin, DateTimeOffset at)
    {
        var facts = new List<Fact>();
        var text = Encoding.UTF8.GetString(body);
        if (text.Length == 0)
        {
            return facts;
        }

        var connection = new Connection(client) { Sid = sid };
        foreach (var packet in EngineIo.DecodePayload(text))
        {
            // ポーリングでは要求ごとに sid がクエリにある（はじめの GET だけは open のパケットから知る）
            connection.Sid = sid ?? SidFromOpen(packet);
            facts.AddRange(DecodeEngineIo(conn, connection, client, "polling", dir, packet, packet.Binary == null ? EngineIo.Encode(packet, supportsBinary: false).Text ?? string.Empty : null, origin, at));
        }

        return facts;
    }

    private IEnumerable<Fact> DecodeEngineIo(long conn, Connection connection, string client, string transport, string dir, EngineIoPacket packet, string? raw, FactOrigin origin, DateTimeOffset at)
    {
        // WebSocket だけで始めた接続は、open のパケットで sid を知る（いままでの読み解きと同じく、その行から sid を付ける）
        if (connection.Sid == null && SidFromOpen(packet) is { } opened)
        {
            connection.Sid = opened;
        }

        var sid = connection.Sid;
        var key = sid ?? ConnectionKey(conn);
        var rawText = raw ?? (packet.Binary != null ? Convert.ToBase64String(packet.Binary) : null);
        if (!packet.Valid)
        {
            yield return Unreadable(origin, at, dir, key, packet.Error ?? "Engine.IO のパケットを読めません", Encoding.UTF8.GetByteCount(rawText ?? string.Empty), rawText);
            yield break;
        }

        if (packet.Type != EngineIoPacketType.Message)
        {
            JsonNode? data = packet.Type == EngineIoPacketType.Open ? ParseJson(packet.Text) : packet.Text == null ? null : JsonValue.Create(packet.Text);
            yield return Message(origin, at, dir, key, conn, client, transport, MessageChannel.Frame, packet.TypeName, data, null, valid: true, error: null, binary: false, keepalive: packet.Type is EngineIoPacketType.Ping or EngineIoPacketType.Pong or EngineIoPacketType.Noop, nsp: null);
            yield break;
        }

        var decoderKey = (sid ?? "?", dir);
        if (!_decoders.TryGetValue(decoderKey, out var state))
        {
            state = (new SocketIoStreamDecoder(), null);
        }

        SocketIoPacket? sio;
        long bytes = 0;
        if (packet.Binary != null)
        {
            bytes = packet.Binary.Length;
            sio = state.Decoder.OnBinary(packet.Binary);
        }
        else
        {
            sio = state.Decoder.OnText(packet.Text ?? string.Empty);
        }

        if (sio == null)
        {
            // 添付を待っている（完成したときに、待ち始めた単位からの範囲を出どころにして、まとめて1件にする）
            _decoders[decoderKey] = (state.Decoder, state.PendingSince ?? origin.First);
            yield break;
        }

        var span = state.PendingSince is { } since && since < origin.First ? new FactOrigin(origin.Stream, since, origin.Last) : origin;
        _decoders[decoderKey] = (state.Decoder, null);
        var correlation = sio.Id?.ToString(CultureInfo.InvariantCulture);
        var binary = sio.Attachments > 0;
        if (!sio.Valid && packet.Binary != null && sio.Type == SocketIoPacketType.BinaryEvent && sio.Data is JsonObject)
        {
            // 添付の途中でないバイナリ（公式の実装は "got binary data when not reconstructing a packet" にする）
            yield return Unreadable(span, at, dir, key, sio.Error ?? "添付の途中でないバイナリ", bytes, rawText);
            yield break;
        }

        switch (sio.Type)
        {
            case SocketIoPacketType.Event or SocketIoPacketType.BinaryEvent:
                yield return Message(span, at, dir, key, conn, client, transport, sio.Id != null ? MessageChannel.Request : MessageChannel.Event, sio.EventName, Arguments(sio), correlation, sio.Valid, sio.Error, binary, keepalive: false, sio.Nsp);
                break;
            case SocketIoPacketType.Ack or SocketIoPacketType.BinaryAck:
                yield return Message(span, at, dir, key, conn, client, transport, MessageChannel.Response, null, Arguments(sio), correlation, sio.Valid, sio.Error, binary, keepalive: false, sio.Nsp);
                break;
            case SocketIoPacketType.Connect when sio.Valid && dir == "s2c":
                var appId = sio.Data is JsonObject obj && obj["sid"] is JsonValue value && value.TryGetValue<string>(out var socketId) ? socketId : null;
                if (appId != null && sid != null)
                {
                    _appIds[sid] = appId;
                }

                yield return new ConnectionFact
                {
                    Seq = ++_seq,
                    At = at,
                    Origin = span,
                    Connection = key,
                    Event = ConnectionEvent.Opened,
                    User = appId == null ? null : _userOfAppId(appId),
                    AppId = appId,
                    Transport = transport,
                };
                break;
            case SocketIoPacketType.Disconnect when sio.Valid:
                var closedAppId = sid == null ? null : _appIds.GetValueOrDefault(sid);
                yield return new ConnectionFact
                {
                    Seq = ++_seq,
                    At = at,
                    Origin = span,
                    Connection = key,
                    Event = ConnectionEvent.Closed,
                    User = closedAppId == null ? null : _userOfAppId(closedAppId),
                    AppId = closedAppId,
                    Transport = transport,
                    Reason = dir == "c2s" ? "利用者が切った（DISCONNECT）" : "アプリが切った（DISCONNECT）",
                };
                break;
            default:
                // connect（c2s）、connect_error、決まりに合わない connect と disconnect
                var data = !sio.Valid && sio.Data is JsonValue ? sio.Data.DeepClone() : sio.Data?.DeepClone();
                yield return Message(span, at, dir, key, conn, client, transport, MessageChannel.Frame, sio.TypeName, data, correlation, sio.Valid, sio.Error, binary, keepalive: false, sio.Nsp);
                break;
        }
    }

    /// <summary>いままでの記録の args と同じ：イベントと確認応答は引数の配列、決まりに合わず中身が値なら、その値。</summary>
    private static JsonNode? Arguments(SocketIoPacket sio) => !sio.Valid && sio.Data is JsonValue ? sio.Data.DeepClone() : sio.Arguments;

    private MessageFact Message(FactOrigin origin, DateTimeOffset at, string dir, string connection, long conn, string client, string transport, MessageChannel channel, string? name, JsonNode? payload, string? correlation, bool valid, string? error, bool binary, bool keepalive, string? nsp)
    {
        var (inline, size, sha) = FactJson.Payload(payload);
        var appId = _appIds.GetValueOrDefault(connection);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["conn"] = conn.ToString(CultureInfo.InvariantCulture),
            ["client"] = client,
        };
        if (nsp != null)
        {
            meta["nsp"] = nsp;
        }

        return new MessageFact
        {
            Seq = ++_seq,
            At = at,
            Origin = origin,
            Direction = dir == "c2s" ? MessageDirection.ToApp : MessageDirection.FromApp,
            Connection = connection,
            User = appId == null ? null : _userOfAppId(appId),
            Channel = channel,
            Name = name,
            Payload = inline,
            PayloadSize = size,
            PayloadSha256 = sha,
            Correlation = correlation,
            Valid = valid,
            Error = valid ? null : error,
            Binary = binary,
            Keepalive = keepalive,
            Transport = transport,
            Meta = meta,
        };
    }

    private UnreadableFact Unreadable(FactOrigin origin, DateTimeOffset at, string dir, string connection, string reason, long bytes, string? excerpt) => new()
    {
        Seq = ++_seq,
        At = at,
        Origin = origin,
        Reason = reason,
        Direction = dir == "c2s" ? MessageDirection.ToApp : MessageDirection.FromApp,
        Connection = connection,
        Bytes = bytes,
        Excerpt = excerpt == null ? null : excerpt.Length > ExcerptLength ? excerpt[..ExcerptLength] : excerpt,
    };

    private static string ConnectionKey(long conn) => "conn-" + conn.ToString(CultureInfo.InvariantCulture);

    private static byte[] SafeBody(WebRawRecord record)
    {
        try
        {
            return record.Body();
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static JsonNode? ParseJson(string? text)
    {
        if (text == null)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    /// <summary>open のパケットから sid を取り出す（いままでの RecordDecoder.SidFromOpen と同じ）。</summary>
    private static string? SidFromOpen(EngineIoPacket packet) => RecordDecoder.SidFromOpen(packet);

    /// <summary>TCP の接続ごとの状態。</summary>
    private sealed class Connection(string client)
    {
        public string Client { get; } = client;

        public bool WebSocket { get; set; }

        public string? Sid { get; set; }
    }
}
