using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Custos.Web.Wire;

namespace Custos.Agent.Proxy;

/// <summary>プロキシの設定。</summary>
public sealed record ProxyOptions(
    IPEndPoint Listen,
    string UpstreamHost,
    int UpstreamPort,
    string RecordsDir,
    string? ControlDir,
    IReadOnlyList<string> BlockPrefixes,
    string SocketIoPath,
    bool BreakAddHeader);

/// <summary>
/// 記録用のプロキシ（段階0の指示書 タスク5、設計書 第13.3節）。
/// - 利用者側からの通信を、アプリへそのまま中継する（内容もヘッダーも変えない。制約5）。
/// - 基盤の生の記録（raw.jsonl）を、プロトコルを解釈せずに残す（接続の開閉、HTTP の要求と応答、WebSocket のメッセージ、遮断と注入）。
///   本文は、プロトコルの経路（ドライバの宣言の ProtocolPaths）だけ残し、ほかの経路は大きさとハッシュだけにする（アダプタ適合キットの作業指示書 タスク3の2）。
///   プロトコル（Socket.IO、Engine.IO など）の読み解きはしない。生の記録から事実を作るのはドライバ。
/// - /__verify/ で始まるパスは遮断する（設計書 第12.6節）。
/// - 管理側が書いた規則で、遅延、エラーの応答、切断、CSS の差し込みを注入する。メッセージ単位の規則は、ドライバが作った形
///   （正規表現と区切りの文字）で当てる（ドライバの IDriver.CompileFaultRules）。
/// </summary>
public sealed class ProxyServer : IDisposable
{
    private static readonly byte[] BlockedResponse = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
    private readonly ProxyOptions _options;
    private readonly RecordSink _sink;
    private readonly RuleWatcher? _rules;
    private readonly HashSet<TcpClient> _clients = [];
    private readonly object _clientsGate = new();
    private long _connCounter;
    private string? _lastDropToken;

    /// <summary>設定を指定して作る。</summary>
    public ProxyServer(ProxyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _sink = new RecordSink(options.RecordsDir);
        if (options.ControlDir != null)
        {
            _rules = new RuleWatcher(Path.Combine(options.ControlDir, "rules.json"));
            _rules.Changed += (_, set) => OnRulesChanged(set);
            _lastDropToken = _rules.Current.DropAllToken;
            _sink.SetRulesVersion(_rules.Current.Version);
        }
    }

    private ProxyRuleSet Rules => _rules?.Current ?? ProxyRuleSet.Empty;

    private void OnRulesChanged(ProxyRuleSet set)
    {
        _sink.SetRulesVersion(set.Version);
        if (set.DropAllToken != null && set.DropAllToken != _lastDropToken)
        {
            _lastDropToken = set.DropAllToken;
            List<TcpClient> clients;
            lock (_clientsGate)
            {
                clients = _clients.ToList();
            }

            foreach (var client in clients)
            {
                client.Dispose();
            }

            Raw(new WebRawRecord { Type = RawRecordTypes.Note, Event = "drop_all", Client = "-", Injected = "drop_all" });
        }
    }

    /// <summary>止まるまで、接続を受け付ける。</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(_options.Listen);
        listener.Start(512);
        Console.Error.WriteLine($"proxy listening on {_options.Listen} -> {_options.UpstreamHost}:{_options.UpstreamPort}");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var conn = Interlocked.Increment(ref _connCounter);
        var remote = client.Client.RemoteEndPoint as IPEndPoint;
        var clientAddress = remote?.Address.MapToIPv4().ToString() ?? "?";
        lock (_clientsGate)
        {
            _clients.Add(client);
        }

        _sink.Connections(1);
        Raw(new WebRawRecord { Type = RawRecordTypes.ConnOpen, Conn = conn, Client = clientAddress });
        TcpClient? upstream = null;
        string? closeReason = null;
        try
        {
            var clientStream = client.GetStream();
            var clientReader = new HttpMessageReader(clientStream);
            HttpMessageReader? upstreamReader = null;
            NetworkStream? upstreamStream = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                var request = await clientReader.ReadHeadAsync(isResponse: false, cancellationToken).ConfigureAwait(false);
                if (request == null)
                {
                    closeReason = "client closed";
                    break;
                }

                var stopwatch = Stopwatch.StartNew();
                var path = request.Path;
                // プロトコルの経路（ドライバの宣言）：その経路と、末尾の / を外した経路の両方（addTrailingSlash: false や、308 で / を外された要求）。本文を生の記録に残す
                var socketIoBase = _options.SocketIoPath.TrimEnd('/');
                var isSocketIo = path == socketIoBase || path.StartsWith(socketIoBase + "/", StringComparison.Ordinal);
                var open = true;
                _sink.Inflight(1);

                try
                {
                    // 遮断：テスト用APIは利用者側から使わせない
                    if (_options.BlockPrefixes.Any(p => path.StartsWith(p, StringComparison.Ordinal)))
                    {
                        await clientReader.ReadBodyAsync(HttpMessageReader.RequestFraming(request), request.ContentLength, _ => Task.CompletedTask, null, cancellationToken).ConfigureAwait(false);
                        await clientStream.WriteAsync(BlockedResponse, cancellationToken).ConfigureAwait(false);
                        var blockedSeq = Raw(RequestRecord(conn, clientAddress, request, null, null, 0, keep: false));
                        Raw(ResponseRecord(conn, clientAddress, request, blockedSeq, 404, string.Empty, null, 0, null, stopwatch, keep: false, injected: null, blocked: true));
                        closeReason = "blocked";
                        break;
                    }

                    // 規則：要求の段階で注入する異常
                    string? injected = null;
                    foreach (var rule in Rules.ForRequest(request.Method, path))
                    {
                        if (!Fires(rule))
                        {
                            continue;
                        }

                        switch (rule.Action)
                        {
                            case "delay":
                                injected = rule.Name;
                                await Task.Delay(rule.DelayMs, cancellationToken).ConfigureAwait(false);
                                break;
                            case "status":
                                injected = rule.Name;
                                await clientReader.ReadBodyAsync(HttpMessageReader.RequestFraming(request), request.ContentLength, _ => Task.CompletedTask, null, cancellationToken).ConfigureAwait(false);
                                var statusText = rule.Status.ToString(CultureInfo.InvariantCulture);
                                await clientStream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {statusText} Injected\r\nContent-Length: 0\r\n\r\n"), cancellationToken).ConfigureAwait(false);
                                var injectedSeq = Raw(RequestRecord(conn, clientAddress, request, null, null, 0, keep: false));
                                Raw(ResponseRecord(conn, clientAddress, request, injectedSeq, rule.Status, string.Empty, null, 0, null, stopwatch, keep: false, injected, blocked: false));
                                continue;
                            case "drop_connection":
                                var droppedSeq = Raw(RequestRecord(conn, clientAddress, request, null, null, 0, keep: false));
                                Raw(ResponseRecord(conn, clientAddress, request, droppedSeq, 0, string.Empty, null, 0, null, stopwatch, keep: false, rule.Name, blocked: false));
                                return;
                        }
                    }

                    if (upstream == null)
                    {
                        upstream = new TcpClient { NoDelay = true };
                        await upstream.ConnectAsync(_options.UpstreamHost, _options.UpstreamPort, cancellationToken).ConfigureAwait(false);
                        upstreamStream = upstream.GetStream();
                        upstreamReader = new HttpMessageReader(upstreamStream);
                    }

                    if (upstreamStream == null || upstreamReader == null)
                    {
                        throw new InvalidOperationException("上流の接続がありません");
                    }

                    var forwardedHead = _options.BreakAddHeader ? AddHeader(request.Raw, "X-Custos-Proxy", "1") : request.Raw;
                    await upstreamStream.WriteAsync(forwardedHead, cancellationToken).ConfigureAwait(false);
                    if (isSocketIo)
                    {
                        _sink.WriteRaw(conn, "c2s", request.Raw);
                    }

                    // 要求の本文：そのまま転送し、プロトコルの経路なら生の記録に残す
                    long requestSeq;
                    var requestBody = new MemoryStream();
                    long requestBytes = 0;
                    var requestFraming = HttpMessageReader.RequestFraming(request);
                    if (isSocketIo && request.Method == "POST" && Rules.Rules.Any(r => r.MessageRegex != null))
                    {
                        // メッセージ単位の規則があるときは、本文を読んでから判断する
                        var buffered = new MemoryStream();
                        await clientReader.ReadBodyAsync(requestFraming, request.ContentLength, raw => { buffered.Write(raw.Span); return Task.CompletedTask; }, d => requestBody.Write(d.Span), cancellationToken).ConfigureAwait(false);
                        requestSeq = Raw(RequestRecord(conn, clientAddress, request, forwardedHead, requestBody.ToArray(), requestBody.Length, keep: true));
                        var action = await ApplyMessageRulesAsync(conn, clientAddress, "c2s", BodyText(requestBody.ToArray()), cancellationToken).ConfigureAwait(false);
                        if (action == "drop_connection")
                        {
                            return;
                        }

                        await upstreamStream.WriteAsync(buffered.ToArray(), cancellationToken).ConfigureAwait(false);
                        _sink.WriteRaw(conn, "c2s", buffered.ToArray());
                        requestBytes = requestBody.Length;
                    }
                    else
                    {
                        await clientReader.ReadBodyAsync(
                            requestFraming,
                            request.ContentLength,
                            async raw =>
                            {
                                await upstreamStream.WriteAsync(raw, cancellationToken).ConfigureAwait(false);
                                if (isSocketIo)
                                {
                                    _sink.WriteRaw(conn, "c2s", raw.Span);
                                }
                            },
                            decoded =>
                            {
                                requestBytes += decoded.Length;
                                if (isSocketIo)
                                {
                                    requestBody.Write(decoded.Span);
                                }
                            },
                            cancellationToken).ConfigureAwait(false);
                        requestSeq = Raw(RequestRecord(conn, clientAddress, request, forwardedHead, isSocketIo ? requestBody.ToArray() : null, requestBytes, keep: isSocketIo));
                    }

                    // 応答の頭（1xx は転送して読み直す）
                    HttpHead? response;
                    while (true)
                    {
                        response = await upstreamReader.ReadHeadAsync(isResponse: true, cancellationToken).ConfigureAwait(false);
                        if (response == null || response.Status is < 100 or >= 200 || response.Status == 101)
                        {
                            break;
                        }

                        await clientStream.WriteAsync(response.Raw, cancellationToken).ConfigureAwait(false);
                    }

                    if (response == null)
                    {
                        closeReason = "upstream closed";
                        break;
                    }

                    // WebSocket への切り替え
                    if (response.Status == 101 && request.IsWebSocketUpgrade)
                    {
                        await clientStream.WriteAsync(response.Raw, cancellationToken).ConfigureAwait(false);
                        if (isSocketIo)
                        {
                            _sink.WriteRaw(conn, "s2c", response.Raw);
                        }

                        Raw(ResponseRecord(conn, clientAddress, request, requestSeq, 101, response.HeaderBlock, null, 0, null, stopwatch, keep: false, injected, blocked: false));
                        if (open)
                        {
                            _sink.Inflight(-1);
                            open = false;
                        }

                        await TunnelAsync(conn, clientAddress, isSocketIo, clientStream, clientReader.TakeBuffered(), upstreamStream, upstreamReader.TakeBuffered(), cancellationToken).ConfigureAwait(false);
                        closeReason = "websocket closed";
                        break;
                    }

                    var contentType = response.Header("Content-Type");
                    var responseFraming = HttpMessageReader.ResponseFraming(response, request.Method);
                    var cssRule = Rules.ForResponse(request.Method, path, contentType).FirstOrDefault(r => r.Action == "inject_css" && Fires(r));
                    var statusRule = Rules.ForResponse(request.Method, path, contentType).FirstOrDefault(r => r.Action == "status" && Fires(r));
                    var delayRule = Rules.ForResponse(request.Method, path, contentType).FirstOrDefault(r => r.Action == "delay" && Fires(r));
                    var responseBody = new MemoryStream();
                    long responseBytes = 0;
                    string? responseHash;
                    var needBuffer = isSocketIo || cssRule != null || statusRule != null || delayRule != null;
                    if (needBuffer)
                    {
                        var rawBody = new MemoryStream();
                        await upstreamReader.ReadBodyAsync(responseFraming, response.ContentLength, raw => { rawBody.Write(raw.Span); return Task.CompletedTask; }, d => responseBody.Write(d.Span), cancellationToken).ConfigureAwait(false);
                        responseBytes = responseBody.Length;
                        responseHash = Convert.ToHexStringLower(SHA256.HashData(responseBody.ToArray()));
                        if (isSocketIo && request.Method == "GET")
                        {
                            var action = await ApplyMessageRulesAsync(conn, clientAddress, "s2c", BodyText(responseBody.ToArray()), cancellationToken).ConfigureAwait(false);
                            if (action == "drop_connection")
                            {
                                return;
                            }
                        }

                        if (delayRule != null)
                        {
                            injected = delayRule.Name;
                            await Task.Delay(delayRule.DelayMs, cancellationToken).ConfigureAwait(false);
                        }

                        if (statusRule != null)
                        {
                            injected = statusRule.Name;
                            var statusText = statusRule.Status.ToString(CultureInfo.InvariantCulture);
                            await clientStream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {statusText} Injected\r\nContent-Length: 0\r\n\r\n"), cancellationToken).ConfigureAwait(false);
                        }
                        else if (cssRule != null && (contentType ?? string.Empty).Contains("text/html", StringComparison.OrdinalIgnoreCase))
                        {
                            injected = cssRule.Name;
                            var (head, body) = InjectCss(response, responseBody.ToArray(), cssRule.Css ?? string.Empty);
                            await clientStream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
                            await clientStream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await clientStream.WriteAsync(response.Raw, cancellationToken).ConfigureAwait(false);
                            await clientStream.WriteAsync(rawBody.ToArray(), cancellationToken).ConfigureAwait(false);
                        }

                        if (isSocketIo)
                        {
                            _sink.WriteRaw(conn, "s2c", response.Raw);
                            _sink.WriteRaw(conn, "s2c", rawBody.ToArray());
                        }
                    }
                    else
                    {
                        await clientStream.WriteAsync(response.Raw, cancellationToken).ConfigureAwait(false);
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        await upstreamReader.ReadBodyAsync(
                            responseFraming,
                            response.ContentLength,
                            raw => clientStream.WriteAsync(raw, cancellationToken).AsTask(),
                            decoded =>
                            {
                                responseBytes += decoded.Length;
                                hash.AppendData(decoded.Span);
                            },
                            cancellationToken).ConfigureAwait(false);
                        responseHash = Convert.ToHexStringLower(hash.GetHashAndReset());
                    }

                    Raw(ResponseRecord(conn, clientAddress, request, requestSeq, response.Status, response.HeaderBlock, isSocketIo ? responseBody.ToArray() : null, responseBytes, responseHash, stopwatch, keep: isSocketIo, injected, blocked: false));
                    if (responseFraming == BodyFraming.UntilClose || request.WantsClose || response.WantsClose)
                    {
                        closeReason = "connection: close";
                        break;
                    }
                }
                finally
                {
                    if (open)
                    {
                        _sink.Inflight(-1);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            closeReason = e.GetType().Name + ": " + e.Message;
        }
        finally
        {
            upstream?.Dispose();
            client.Dispose();
            lock (_clientsGate)
            {
                _clients.Remove(client);
            }

            _sink.Connections(-1);
            _sink.CloseRaw(conn);
            Raw(new WebRawRecord { Type = RawRecordTypes.ConnClose, Conn = conn, Client = clientAddress, Reason = closeReason });
        }
    }

    private static bool Fires(ProxyRule rule) => rule.Probability >= 1.0 || Random.Shared.NextDouble() < rule.Probability;

    /// <summary>
    /// メッセージ単位の規則（遅延、切断）を、HTTP の本文に当てる。本文は規則の区切りの文字で分け、分けたものごとに正規表現で当てる。
    /// 切断したら "drop_connection" を返す。
    /// </summary>
    private async Task<string?> ApplyMessageRulesAsync(long conn, string clientAddress, string dir, string body, CancellationToken cancellationToken)
    {
        if (!Rules.Rules.Any(r => r.MessageRegex != null) || body.Length == 0)
        {
            return null;
        }

        foreach (var rule in Rules.ForMessages(dir, body))
        {
            if (!Fires(rule))
            {
                continue;
            }

            if (rule.Action == "delay")
            {
                await Task.Delay(rule.DelayMs, cancellationToken).ConfigureAwait(false);
            }
            else if (rule.Action == "drop_connection")
            {
                Raw(new WebRawRecord { Type = RawRecordTypes.Note, Event = "drop", Conn = conn, Client = clientAddress, Dir = dir, Injected = rule.Name });
                return "drop_connection";
            }
        }

        return null;
    }

    /// <summary>本文を文字列にする（UTF-8。プロトコルの経路の本文だけに使う）。</summary>
    private static string BodyText(byte[] body) => Encoding.UTF8.GetString(body);

    private async Task TunnelAsync(
        long conn,
        string clientAddress,
        bool isSocketIo,
        NetworkStream clientStream,
        ReadOnlyMemory<byte> clientBuffered,
        NetworkStream upstreamStream,
        ReadOnlyMemory<byte> upstreamBuffered,
        CancellationToken cancellationToken)
    {
        _sink.WebSockets(1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var c2s = PumpAsync(conn, clientAddress, isSocketIo, "c2s", clientStream, clientBuffered, upstreamStream, linked);
        var s2c = PumpAsync(conn, clientAddress, isSocketIo, "s2c", upstreamStream, upstreamBuffered, clientStream, linked);
        await Task.WhenAny(c2s, s2c).ConfigureAwait(false);
        await linked.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(c2s, s2c).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }

        _sink.WebSockets(-1);
    }

    private async Task PumpAsync(
        long conn,
        string clientAddress,
        bool isSocketIo,
        string dir,
        NetworkStream from,
        ReadOnlyMemory<byte> buffered,
        NetworkStream to,
        CancellationTokenSource linked)
    {
        var parser = new WebSocketFrameParser();
        var buffer = new byte[64 * 1024];
        var pending = buffered;
        try
        {
            while (!linked.IsCancellationRequested)
            {
                ReadOnlyMemory<byte> chunk;
                if (pending.Length > 0)
                {
                    chunk = pending;
                    pending = ReadOnlyMemory<byte>.Empty;
                }
                else
                {
                    var read = await from.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        return;
                    }

                    chunk = buffer.AsMemory(0, read).ToArray();
                }

                foreach (var message in parser.Feed(chunk.Span))
                {
                    // メッセージ単位の規則（遅延、切断）：圧縮していないテキストのメッセージだけに当てる
                    if (isSocketIo && message.Kind == "text" && !message.Compressed && Rules.Rules.Any(r => r.MessageRegex != null))
                    {
                        var action = await ApplyMessageRulesAsync(conn, clientAddress, dir, Encoding.UTF8.GetString(message.Payload), linked.Token).ConfigureAwait(false);
                        if (action == "drop_connection")
                        {
                            return;
                        }
                    }

                    foreach (var frame in message.RawFrames)
                    {
                        await to.WriteAsync(frame, linked.Token).ConfigureAwait(false);
                        if (isSocketIo)
                        {
                            _sink.WriteRaw(conn, dir, frame);
                        }
                    }

                    Raw(new WebRawRecord
                    {
                        Type = RawRecordTypes.WsMessage,
                        Conn = conn,
                        Client = clientAddress,
                        Dir = dir,
                        Opcode = message.Kind,
                        Compressed = message.Compressed ? true : null,
                        BodyKept = isSocketIo ? true : null,
                        BodyB64 = isSocketIo ? Convert.ToBase64String(message.Payload) : null,
                        BodySize = message.Payload.Length,
                    });

                    if (message.IsClose)
                    {
                        return;
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    /// <summary>基盤の生の記録を1単位書く。通し番号を返す。</summary>
    private long Raw(WebRawRecord record) => _sink.WriteRawRecord(record);

    /// <summary>HTTP の要求の生の記録。keep なら本文を残す（プロトコルの経路）。</summary>
    private static WebRawRecord RequestRecord(long conn, string client, HttpHead request, byte[]? forwardedHead, byte[]? body, long size, bool keep) => new()
    {
        Type = RawRecordTypes.HttpRequest,
        Conn = conn,
        Client = client,
        Method = request.Method,
        Target = request.Target,
        Headers = request.HeaderBlock,
        ForwardedHeaders = forwardedHead == null ? null : HttpMessageReader.Parse(forwardedHead, false).HeaderBlock,
        BodyKept = keep ? true : null,
        BodyB64 = keep && body != null ? Convert.ToBase64String(body) : null,
        BodySize = size,
    };

    /// <summary>HTTP の応答の生の記録（アプリから受け取ったもの）。keep なら本文を残す。</summary>
    private static WebRawRecord ResponseRecord(long conn, string client, HttpHead request, long requestSeq, int status, string headers, byte[]? body, long size, string? hash, Stopwatch stopwatch, bool keep, string? injected, bool blocked) => new()
    {
        Type = RawRecordTypes.HttpResponse,
        Conn = conn,
        Client = client,
        Method = request.Method,
        Target = request.Target,
        Status = status,
        Headers = headers,
        RequestSeq = requestSeq,
        BodyKept = keep ? true : null,
        BodyB64 = keep && body != null ? Convert.ToBase64String(body) : null,
        BodySize = size,
        BodySha256 = hash,
        DurationMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 3),
        Injected = injected,
        Blocked = blocked ? true : null,
    };

    /// <summary>わざと壊す確認（E-4）のため、転送する要求にヘッダーを足す。</summary>
    private static byte[] AddHeader(byte[] head, string name, string value)
    {
        var text = Encoding.Latin1.GetString(head);
        var index = text.LastIndexOf("\r\n\r\n", StringComparison.Ordinal);
        var modified = text[..index] + $"\r\n{name}: {value}" + text[index..];
        return Encoding.Latin1.GetBytes(modified);
    }

    /// <summary>HTML の応答に CSS を差し込む（レイアウト崩れの注入。設計書 第19.4節）。</summary>
    private static (byte[] Head, byte[] Body) InjectCss(HttpHead response, byte[] body, string css)
    {
        var encoding = response.Header("Content-Encoding")?.Trim().ToLowerInvariant();
        byte[] plain = encoding switch
        {
            "gzip" => Decompress(new GZipStream(new MemoryStream(body), CompressionMode.Decompress)),
            "br" => Decompress(new BrotliStream(new MemoryStream(body), CompressionMode.Decompress)),
            "deflate" => Decompress(new ZLibStream(new MemoryStream(body), CompressionMode.Decompress)),
            _ => body,
        };
        var html = Encoding.UTF8.GetString(plain);
        var style = $"<style>{css}</style>";
        var at = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        html = at >= 0 ? html.Insert(at, style) : style + html;
        var newBody = Encoding.UTF8.GetBytes(html);
        var lines = new List<string> { response.StartLine };
        foreach (var header in response.Headers)
        {
            if (header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || header.Name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)
                || header.Name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lines.Add($"{header.Name}: {header.Value}");
        }

        lines.Add("Content-Length: " + newBody.Length.ToString(CultureInfo.InvariantCulture));
        var head = Encoding.Latin1.GetBytes(string.Join("\r\n", lines) + "\r\n\r\n");
        return (head, newBody);
    }

    private static byte[] Decompress(Stream stream)
    {
        using (stream)
        {
            using var output = new MemoryStream();
            stream.CopyTo(output);
            return output.ToArray();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _rules?.Dispose();
        _sink.Dispose();
    }
}
