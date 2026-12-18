using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Util;
using Custos.Drivers.WebSocketIO.Wire;
using Custos.Web.Wire;

namespace Custos.Drivers.WebSocketIO;

/// <summary>
/// web-socketio のドライバ（アダプタ適合キットの作業指示書 第4.1節の「ドライバ」の層。契約は <see cref="IDriver"/>）。
/// - 事実：基盤の生の記録（raw.jsonl）を <see cref="SocketIOInterpreter"/> で Engine.IO と Socket.IO に解く。
/// - 操作：利用者として話すコンテナの部品（custos-client）の RPC（user.connect、user.emit、raw.connect と raw.send、user.disconnect）。
/// - 制御：アプリの中の部品（drivers/web-socketio/testapi。テスト用ビルドだけ）の /__verify/*。
/// 渡されるのは <see cref="DriverContext"/> だけで、判定の型、検証設定、Docker、結果の保存先には触れない。
/// </summary>
public sealed class WebSocketIODriver : IDriver
{
    /// <summary>app.yaml の adapter に書く名前。</summary>
    public const string DriverName = "web-socketio";

    /// <summary>ドライバの版。</summary>
    public const string DriverVersion = "1.0.0";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private readonly DriverContext _context;
    private readonly object _gate = new();
    private readonly SocketIOInterpreter _interpreter;
    private readonly List<Fact> _facts = [];
    private readonly Dictionary<string, string> _users = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stickyFaults = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rawSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<long, long> _openRequests = [];
    private readonly Dictionary<long, long> _parkedRequests = [];
    private DateTimeOffset _lastActivity = DateTimeOffset.MinValue;
    private readonly Dictionary<string, int> _stickyHits = new(StringComparer.Ordinal);
    private readonly string _usersPath;

    /// <summary>作る。基盤が渡す <see cref="DriverContext"/> だけを使う。</summary>
    public WebSocketIODriver(DriverContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        Directory.CreateDirectory(context.StateDirectory);
        _usersPath = Path.Combine(context.StateDirectory, "users.jsonl");
        LoadUsers();
        _interpreter = new SocketIOInterpreter([context.Settings.ProtocolPath], UserOf);
        Declaration = Declare(context.Settings);
    }

    /// <inheritdoc />
    public DriverDeclaration Declaration { get; }

    /// <summary>ほかの部品から見た、残している異常（リセットの後に有効にし直すもの）の当たった回数の累計。</summary>
    public IReadOnlyDictionary<string, int> StickyFaultHits => _stickyHits;

    /// <summary>利用者として話す部品（custos-client。client と attacker のコンテナ）のプロジェクト（フレームワークのリポジトリからの相対）。</summary>
    public const string UserAgentProject = "drivers/web-socketio/src/Custos.Drivers.WebSocketIO.Client/Custos.Drivers.WebSocketIO.Client.csproj";

    /// <summary>テスト用ビルドに入れるアプリの中の部品（テスト用API）の置き場所（フレームワークのリポジトリからの相対）。</summary>
    public const string InAppPartDir = "drivers/web-socketio/testapi";

    /// <summary>能力の宣言。テスト用API があるときだけ、時計・乱数・異常を宣言する。</summary>
    public static DriverDeclaration Declare(DriverSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var capabilities = new List<DriverCapability>
        {
            new(DriverCapabilities.FactsConnection, 1),
            new(DriverCapabilities.FactsMessage, 1),
            new(DriverCapabilities.FactsState, 1),
            new(DriverCapabilities.OpsSession, 1),
            new(DriverCapabilities.OpsRaw, 1, "Engine.IO のテキストの枠（ポーリングで送る）"),
            new(DriverCapabilities.OpsConcurrent, 1),
            new(DriverCapabilities.OpsBot, 1),
            new(DriverCapabilities.OpsLoad, 1),
            new(DriverCapabilities.ControlSettle, 1),
            new(DriverCapabilities.ControlReset, 1),
        };
        if (settings.TestApi)
        {
            capabilities.Add(new(DriverCapabilities.ControlClock, 1, "テスト用API の /__verify/clock"));
            capabilities.Add(new(DriverCapabilities.ControlSeed, 1, "テスト用API の /__verify/seed"));
            capabilities.Add(new(DriverCapabilities.ControlFaults, 1, "テスト用API の /__verify/faults"));
        }

        return new DriverDeclaration(
            DriverName,
            DriverVersion,
            DriverDeclaration.CurrentProtocolVersion,
            capabilities,
            new DriverDeployment(
                UserAgentProject,
                "deploy/client.Dockerfile",
                InAppPartDir,
                [settings.ProtocolPath],
                ["/__verify/"],
                ["polling", "websocket", "upgrade"],
                ["GET /__verify/capabilities", "POST /__verify/settle", "POST /__verify/clock", "POST /__verify/seed", "POST /__verify/reset", "GET /__verify/faults"]),
            new DriverAgentHints("Socket.IO のクライアントは require('socket.io-client') で使えます（{ path: '/socket.io', addTrailingSlash: false }）。", "socket.id"));
    }

    /// <inheritdoc />
    public async Task<DriverHealth> HealthAsync(CancellationToken cancellationToken)
    {
        // Engine.IO の握手（ポーリングの最初の GET）が通るか。管理側からアプリのポートへ直接送る
        var path = _context.Settings.ProtocolPath + "?EIO=4&transport=polling";
        var response = await _context.Management.RequestAsync(ManagementPort.App, "GET", path, null, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        var ok = response.Status == 200 && (response.Text ?? string.Empty).StartsWith('0');
        return new DriverHealth(ok, response.Status > 0, ok ? "Engine.IO の握手が通りました" : $"Engine.IO の握手が通りません（{response.Status}）：{Excerpt(response.Text)}");
    }

    /// <inheritdoc />
    public async Task<OpenResult> OpenAsync(DriverUser user, OpenOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(options);
        var url = (options.Url ?? _context.Settings.PublicUrl).ToString();
        if (options.Raw)
        {
            // 壊れた形の入力を送るための生の接続（Engine.IO のセッションを開き、既定では名前空間にもつなぐ）
            var raw = new JsonObject
            {
                ["name"] = user.Name,
                ["url"] = url,
                ["path"] = _context.Settings.ProtocolPath,
                ["connect_namespace"] = options.Extra?.GetValueOrDefault("connect_namespace") is not "false",
            };
            if (options.Transport != null)
            {
                raw["transport"] = options.Transport;
            }

            if (options.Headers != null)
            {
                raw["headers"] = ToObject(options.Headers);
            }

            var opened = await _context.UserAgents.CallAsync(user.Via, "raw.connect", raw, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false) as JsonObject ?? [];
            _rawSessions.Add(user.Name);
            return new OpenResult(true, opened["sid"]?.GetValue<string>(), null, opened["state"]?.ToString());
        }

        var parameters = new JsonObject
        {
            ["user"] = user.Name,
            ["url"] = url,
            ["timeout_ms"] = (long)(options.Timeout ?? TimeSpan.FromSeconds(15)).TotalMilliseconds,
            ["path"] = _context.Settings.ProtocolPath,
        };
        if (options.Transport != null)
        {
            parameters["transport"] = options.Transport;
        }

        if (options.Headers != null)
        {
            parameters["headers"] = ToObject(options.Headers);
        }

        if (options.Query != null)
        {
            parameters["query"] = ToObject(options.Query);
        }

        var result = await _context.UserAgents.CallAsync(user.Via, "user.connect", parameters, (options.Timeout ?? TimeSpan.FromSeconds(15)) + TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false) as JsonObject ?? [];
        var appId = result["socket_id"]?.GetValue<string>();
        var connected = result["connected"]?.GetValue<bool>() == true;
        if (appId != null)
        {
            RememberUser(appId, user);
        }

        string? connection;
        lock (_gate)
        {
            CatchUp();
            connection = appId == null ? null : _interpreter.AppIds.FirstOrDefault(p => p.Value == appId).Key;
        }

        return new OpenResult(connected, connection, appId, connected ? null : "接続できませんでした");
    }

    /// <inheritdoc />
    public async Task<SendResult> SendAsync(DriverUser user, DriverInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(input);
        var timeout = input.Timeout ?? TimeSpan.FromSeconds(10);
        if (input.Raw is { } raw)
        {
            // 壊れた形：Engine.IO の枠をそのまま送る（直さない）。生の接続を開いていなければ、ここで開く
            if (!_rawSessions.Contains(user.Name))
            {
                await OpenAsync(user, new OpenOptions(Raw: true), cancellationToken).ConfigureAwait(false);
            }

            var frame = new JsonObject { ["name"] = user.Name };
            if (raw.Text != null)
            {
                frame["text"] = raw.Text;
            }
            else if (raw.Base64 != null)
            {
                frame["binary_b64"] = raw.Base64;
            }
            else
            {
                return new SendResult(SendStatus.NotSendable, "壊れた形の入力に、中身（text か base64）がありません", null);
            }

            await _context.UserAgents.CallAsync(user.Via, "raw.send", frame, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return new SendResult(SendStatus.Sent, null, null);
        }

        if (input.Name == null)
        {
            return new SendResult(SendStatus.NotSendable, "Socket.IO のイベントには名前が要ります", null);
        }

        if (input.Payload is not JsonArray args)
        {
            // 引数の配列でない中身は、Socket.IO の emit では表せない。形を変えて送ることはしない（壊れた形は Raw で送る）
            return new SendResult(SendStatus.NotSendable, "Socket.IO のイベントの中身は、引数の配列にする（ほかの形は DriverInput.Raw で送る）", null);
        }

        if (input.Channel is not (MessageChannel.Event or MessageChannel.Request))
        {
            return new SendResult(SendStatus.NotSendable, $"利用者からは {input.Channel} を送れません（Event か Request）", null);
        }

        var parameters = new JsonObject
        {
            ["user"] = user.Name,
            ["event"] = input.Name,
            ["args"] = args.DeepClone(),
            ["ack"] = input.Channel == MessageChannel.Request,
            ["timeout_ms"] = (long)timeout.TotalMilliseconds,
        };
        if (input.Remember is { Count: > 0 } remember)
        {
            parameters["remember"] = ToObject(remember);
        }

        var result = await _context.UserAgents.CallAsync(user.Via, "user.emit", parameters, timeout + TimeSpan.FromSeconds(50), cancellationToken).ConfigureAwait(false) as JsonObject ?? [];
        return new SendResult(SendStatus.Sent, null, result["ack"]?.DeepClone());
    }

    /// <inheritdoc />
    public async Task SendConcurrentAsync(IReadOnlyList<(DriverUser User, DriverInput Input)> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var list = new JsonArray();
        foreach (var (user, input) in items)
        {
            if (input.Name == null || input.Payload is not JsonArray args || input.Raw != null)
            {
                throw new CustosException("同時に送れるのは、名前と引数の配列のある Socket.IO のイベントだけです（形を変えて送ることはしない）");
            }

            list.Add(new JsonObject { ["user"] = user.Name, ["event"] = input.Name, ["args"] = args.DeepClone() });
        }

        await _context.UserAgents.CallAsync(DriverUser.Honest, "users.emit_concurrent", new JsonObject { ["items"] = list }, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RememberAsync(DriverUser user, string key, string value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await _context.UserAgents.CallAsync(user.Via, "user.remember", new JsonObject { ["user"] = user.Name, ["key"] = key, ["value"] = value }, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<JsonObject> PlayBotAsync(string via, JsonObject request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await _context.UserAgents.CallAsync(via, "bot.play", request, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false) as JsonObject ?? [];
    }

    /// <inheritdoc />
    public IReadOnlyList<MalformedInput> MalformedInputs(string name, JsonNode? payload)
    {
        ArgumentNullException.ThrowIfNull(name);

        // Socket.IO の EVENT の枠（42[...]）を崩す。JSON は JavaScript の JSON.stringify と同じ形で書く
        var first = payload is JsonArray args && args.Count > 0 ? args[0] : null;
        var json = JsJson.Stringify(first);
        var escapedName = JsJson.Stringify(JsonValue.Create(name));
        static MalformedInput Text(string mutation, string text) => new(mutation, new DriverRawInput(text, null));
        return
        [
            Text("raw_truncated_json", $"42[{escapedName},{json[..Math.Max(1, json.Length / 2)]}"),
            Text("raw_object_payload", "42{\"a\":1}"),
            Text("raw_reserved_event", "42[\"disconnect\"]"),
            Text("raw_numeric_event_name", "42[1,2,3]"),
            Text("raw_huge_ack_id", $"4299999999999999999999[{escapedName},{json}]"),
            Text("raw_binary_without_attachment", $"451-[{escapedName},{{\"_placeholder\":true,\"num\":0}}]"),
            Text("raw_placeholder_out_of_range", $"451-[{escapedName},{{\"_placeholder\":true,\"num\":99}}]"),
            Text("raw_unknown_namespace", $"42/admin,[{escapedName},{json}]"),
            Text("raw_unknown_packet_type", "49"),
            Text("raw_deep_nesting", $"42[{escapedName},{new string('[', 2000)}{new string(']', 2000)}]"),
            Text("raw_huge_payload", $"42[{escapedName},\"{new string('A', 40_000)}\"]"),
            Text("raw_engine_noop", "6"),
        ];
    }

    /// <inheritdoc />
    public async Task CloseAsync(DriverUser user, bool forget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (_rawSessions.Remove(user.Name))
        {
            await _context.UserAgents.CallAsync(user.Via, "raw.close", new JsonObject { ["name"] = user.Name }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return;
        }

        await _context.UserAgents.CallAsync(user.Via, forget ? "user.remove" : "user.disconnect", new JsonObject { ["user"] = user.Name }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IReadOnlyList<Fact> Facts(long since)
    {
        lock (_gate)
        {
            CatchUp();
            return _facts.Where(f => f.Seq > since).Select(WithUser).ToList();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<StateFact> ReadState(CommunicationStateKey key, long fromRawSeq)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            CatchUp();

            // 利用者ごとに、最後に届いた知らせの中身の最初の要素に JSONPath を当てた値（いままでの LatestBySocket と同じ）
            var latest = new Dictionary<string, (MessageFact Message, JsonNode? Value)>(StringComparer.Ordinal);
            foreach (var message in _facts.OfType<MessageFact>())
            {
                if (message.Direction != MessageDirection.FromApp || message.Channel is not (MessageChannel.Event or MessageChannel.Request)
                    || message.Name == null || !key.Events.Contains(message.Name, StringComparer.Ordinal)
                    || message.Origin.Last <= fromRawSeq || message.Connection.StartsWith("conn-", StringComparison.Ordinal)
                    || message.Payload is not JsonArray args || args.Count == 0)
                {
                    continue;
                }

                var values = Json.SelectPath(args[0], key.Path);
                if (values.Count == 0)
                {
                    continue;
                }

                var entity = _interpreter.AppIds.TryGetValue(message.Connection, out var appId) ? appId : message.Connection;
                latest[entity] = (message, values[0]?.DeepClone());
            }

            return latest.Select(pair => new StateFact
            {
                Seq = pair.Value.Message.Seq,
                At = pair.Value.Message.At,
                Origin = pair.Value.Message.Origin,
                Key = key.Key,
                Entity = pair.Key,
                User = UserOf(pair.Key),
                Value = pair.Value.Value,
                Source = "message",
            }).ToList();
        }
    }

    /// <inheritdoc />
    public async Task<ControlFact> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string? inApp = null;
        long? controlSeq = null;
        if (_context.Settings.TestApi)
        {
            // アプリの中の非同期の処理（タイマー、DB の書き込み、キュー）が止まるまで待つ
            var response = await _context.Management.RequestAsync(ManagementPort.Control, "POST", "/__verify/settle", new JsonObject { ["quiet_ms"] = (long)quiet.TotalMilliseconds, ["timeout_ms"] = (long)timeout.TotalMilliseconds }, timeout + TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            controlSeq = response.Seq;
            inApp = response.Status == 200 ? "アプリの中は止まりました" : $"アプリの中が止まりません（{response.Status}）";
        }

        // 通信の静けさ：生存確認を除く送受信がなく、答えの返っていない要求（長いポーリングを除く）がない時間が quiet 続く
        while (true)
        {
            var (lastActivity, open) = TrafficState();
            var now = DateTimeOffset.UtcNow;
            if (open == 0 && now - lastActivity >= quiet)
            {
                return Control(ControlAction.Settle, true, (inApp == null ? string.Empty : inApp + "。") + $"通信が {quiet.TotalMilliseconds:F0} ms 止まりました", controlSeq, new JsonObject { ["waited_ms"] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1) });
            }

            if (stopwatch.Elapsed >= timeout)
            {
                return Control(ControlAction.Settle, false, $"時間内に止まりませんでした（答えの返っていない要求 {open} 件）", controlSeq, new JsonObject { ["waited_ms"] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1) });
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<ControlFact> ResetAsync(ResetPhase phase, CancellationToken cancellationToken)
    {
        if (phase == ResetPhase.Before)
        {
            long? seq = null;
            if (_context.Settings.TestApi && _stickyFaults.Count > 0)
            {
                // 再起動で消える前に、残している異常の当たった回数を足す
                var response = await _context.Management.RequestAsync(ManagementPort.Control, "GET", "/__verify/faults", null, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                seq = response.Seq;
                foreach (var fault in (response.Body?["faults"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (fault["name"]?.ToString() is { } name && _stickyFaults.Contains(name) && fault["hits"] is JsonValue v && v.TryGetValue<int>(out var hits))
                    {
                        _stickyHits[name] = _stickyHits.GetValueOrDefault(name) + hits;
                    }
                }
            }

            // 利用者側の接続を片付ける（残すと、アプリの再起動の後に再接続して状態を変える）。片付けに失敗しても、リセットは続ける
            foreach (var via in new[] { DriverUser.Honest, DriverUser.Attacker })
            {
                try
                {
                    await _context.UserAgents.CallAsync(via, "users.clear", [], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                catch (CustosException e)
                {
                    _context.Log($"利用者側の片付けに失敗しました（users.clear）：{e.Message}");
                }
            }

            _rawSessions.Clear();
            return Control(ControlAction.Reset, true, "利用者の接続を片付けました", seq, new JsonObject { ["phase"] = "before" });
        }

        long? last = null;
        if (_stickyFaults.Count > 0)
        {
            var names = new JsonArray(_stickyFaults.Order(StringComparer.Ordinal).Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            var response = await _context.Management.RequestAsync(ManagementPort.Control, "POST", "/__verify/faults", new JsonObject { ["enable"] = names }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            last = response.Seq;
        }

        return Control(ControlAction.Reset, true, _stickyFaults.Count == 0 ? "ドライバの側で戻すものはありません" : $"残している異常 {_stickyFaults.Count} 件を有効にし直しました", last, new JsonObject { ["phase"] = "after" });
    }

    /// <inheritdoc />
    public async Task<ControlFact> ClockAsync(ClockCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        Require(DriverCapabilities.ControlClock);
        var body = new JsonObject { ["action"] = command.Action };
        if (command.Milliseconds is { } ms)
        {
            body["ms"] = ms;
        }

        if (command.EpochMs is { } epoch)
        {
            body["epoch_ms"] = epoch;
        }

        var response = await _context.Management.RequestAsync(ManagementPort.Control, "POST", "/__verify/clock", body, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return Control(ControlAction.Clock, response.Status == 200, $"時計：{command.Action}（{response.Status}）", response.Seq, response.Body?.DeepClone());
    }

    /// <inheritdoc />
    public async Task<ControlFact> SeedAsync(string? seed, int sample, CancellationToken cancellationToken)
    {
        Require(DriverCapabilities.ControlSeed);
        var body = new JsonObject { ["seed"] = seed };
        if (sample > 0)
        {
            body["sample"] = sample;
        }

        var response = await _context.Management.RequestAsync(ManagementPort.Control, "POST", "/__verify/seed", body, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return Control(ControlAction.Seed, response.Status == 200, $"乱数の種：{seed ?? "（本物の乱数に戻す）"}（{response.Status}）", response.Seq, response.Body?.DeepClone());
    }

    /// <inheritdoc />
    public async Task<DriverPartReport> InAppPartAsync(CancellationToken cancellationToken)
    {
        if (!_context.Settings.TestApi)
        {
            return new DriverPartReport(false, 0, null, null, null);
        }

        var response = await _context.Management.RequestAsync(ManagementPort.Control, "GET", "/__verify/capabilities", null, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        return new DriverPartReport(true, response.Status, response.Body?["protocol_version"]?.ToString(), response.Body?.DeepClone(), response.Seq);
    }

    /// <inheritdoc />
    public async Task<ControlFact> FaultAsync(string name, bool enabled, bool sticky, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(name);
        Require(DriverCapabilities.ControlFaults);
        var response = await _context.Management.RequestAsync(ManagementPort.Control, "POST", "/__verify/faults", new JsonObject { ["name"] = name, ["enabled"] = enabled }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (enabled && sticky)
        {
            // 残している異常の当たった回数は、有効にしたときから数え直す
            _stickyFaults.Add(name);
            _stickyHits.Remove(name);
        }
        else if (!enabled)
        {
            _stickyFaults.Remove(name);
        }

        return Control(ControlAction.Fault, response.Status == 200, $"異常 {name}：{(enabled ? "有効" : "無効")}（{response.Status}）", response.Seq, response.Body?.DeepClone());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DriverFault>> FaultsAsync(CancellationToken cancellationToken)
    {
        Require(DriverCapabilities.ControlFaults);
        var response = await _context.Management.RequestAsync(ManagementPort.Control, "GET", "/__verify/faults", null, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var list = new List<DriverFault>();
        foreach (var fault in (response.Body?["faults"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = fault["name"]?.ToString() ?? string.Empty;
            int? hits = fault["hits"] is JsonValue v && v.TryGetValue<int>(out var count) ? count + _stickyHits.GetValueOrDefault(name) : null;
            list.Add(new DriverFault(name, fault["enabled"]?.GetValue<bool>() == true, fault["loaded"]?.GetValue<bool>() != false, hits));
        }

        return list;
    }

    /// <inheritdoc />
    public JsonArray CompileFaultRules(JsonArray rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var compiled = new JsonArray();
        foreach (var node in rules)
        {
            if (node is not JsonObject rule || rule["match"] is not JsonObject match || match["event"]?.GetValue<string>() is not { } name)
            {
                compiled.Add(node?.DeepClone());
                continue;
            }

            // Engine.IO の message（4）の中の Socket.IO の EVENT（2）か BINARY_EVENT（5。添付の数-）。名前空間（/nsp,）と確認応答の ID は省けるもの。
            // 名前は JavaScript の JSON.stringify と同じ形で書かれる。ポーリングの本文は、パケットを \u001e で区切る
            var head = "^4[25](?:\\d+-)?(?:/[^,]*,)?\\d*\\[";
            var pattern = name == "*" ? head + "\"" : head + System.Text.RegularExpressions.Regex.Escape(JsJson.Stringify(JsonValue.Create(name)));
            var copy = (JsonObject)rule.DeepClone();
            var newMatch = (JsonObject)match.DeepClone();
            newMatch["message_regex"] = pattern;
            newMatch["split"] = "\u001e";
            copy["match"] = newMatch;
            compiled.Add(copy);
        }

        return compiled;
    }

    /// <inheritdoc />
    public async Task<DriverLoadResult> RunLoadAsync(DriverLoad request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Require(DriverCapabilities.OpsLoad);
        var parameters = new JsonObject
        {
            ["url"] = _context.Settings.PublicUrl.ToString(),
            ["games"] = request.Games,
            ["concurrency"] = request.Concurrency,
            ["seed"] = request.Seed,
            ["path"] = _context.Settings.ProtocolPath,
            ["headers"] = request.Headers == null ? null : ToObject(request.Headers),
            ["protocol"] = request.BotProtocol.DeepClone(),
            ["setup"] = request.Setup.DeepClone(),
            ["game_timeout_ms"] = (long)request.GameTimeout.TotalMilliseconds,
        };
        if (request.Transport != null)
        {
            parameters["transport"] = request.Transport;
        }

        var load = await _context.UserAgents.CallAsync(DriverUser.Honest, "load.run", parameters, TimeSpan.FromMinutes(20), cancellationToken).ConfigureAwait(false) as JsonObject ?? [];
        static List<double> Numbers(JsonNode? node) => (node as JsonArray ?? []).Select(v => v?.GetValue<double>() ?? 0).ToList();
        return new DriverLoadResult(
            load["completed"]?.GetValue<int>() ?? 0,
            load["moves"]?.GetValue<int>() ?? 0,
            load["error_rate"]?.GetValue<double>() ?? 0,
            Numbers(load["latency_ms"]),
            Numbers(load["send_lag_ms"]),
            load["wall_ms"]?.GetValue<long>(),
            load["cpu_ms"]?.GetValue<double>() ?? 0);
    }

    /// <inheritdoc />
    public async Task<ControlFact> ClearFaultsAsync(CancellationToken cancellationToken)
    {
        Require(DriverCapabilities.ControlFaults);
        _stickyFaults.Clear();
        _stickyHits.Clear();
        var response = await _context.Management.RequestAsync(ManagementPort.Control, "POST", "/__verify/faults", new JsonObject { ["disable_all"] = true }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return Control(ControlAction.Fault, response.Status == 200, $"異常をすべて無効にしました（{response.Status}）", response.Seq, response.Body?.DeepClone());
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>生の記録の新しい分を事実にし、通信の動きを数える（鍵の中で呼ぶ）。</summary>
    private void CatchUp()
    {
        foreach (var record in _context.Raw.Read(RawStreams.Traffic, _interpreter.LastRawSeq))
        {
            var web = WebRawJson.FromNode(record.Data);
            if (web == null)
            {
                continue;
            }

            Track(web);
            var facts = _interpreter.Feed(web);
            _facts.AddRange(facts);
            foreach (var message in facts.OfType<MessageFact>().Where(m => !m.Keepalive))
            {
                _lastActivity = Max(_lastActivity, message.At);
            }
        }
    }

    /// <summary>
    /// 完了待ちの「動き」を数える。長いポーリング（sid のある polling の GET）は、答えを待つのが普通なので、開いている要求にも動きにも数えない。
    /// 生存確認（ping、pong、noop）だけの送受信も動きに数えない（いままでの記録用のプロキシと同じ）。
    /// </summary>
    private void Track(WebRawRecord record)
    {
        switch (record.Type)
        {
            case RawRecordTypes.HttpRequest:
                var target = record.Target ?? string.Empty;
                if (record.Method == "GET" && HttpTarget.Query(target, "transport") == "polling" && HttpTarget.Query(target, "sid") != null)
                {
                    _parkedRequests[record.Seq] = record.Conn;
                }
                else
                {
                    _openRequests[record.Seq] = record.Conn;
                    _lastActivity = Max(_lastActivity, record.Ts);
                }

                break;
            case RawRecordTypes.HttpResponse:
                var request = record.RequestSeq ?? 0;
                if (!_parkedRequests.Remove(request))
                {
                    _lastActivity = Max(_lastActivity, record.Ts);
                }

                _openRequests.Remove(request);
                break;
            case RawRecordTypes.Note:
                _lastActivity = Max(_lastActivity, record.Ts);
                break;
            case RawRecordTypes.ConnClose:
                // 応答を返さずに閉じた接続の要求は、もう開いていない（記録用のプロキシも、要求の後始末で数から外していた）
                foreach (var seq in _openRequests.Where(p => p.Value == record.Conn).Select(p => p.Key).ToList())
                {
                    _openRequests.Remove(seq);
                }

                foreach (var seq in _parkedRequests.Where(p => p.Value == record.Conn).Select(p => p.Key).ToList())
                {
                    _parkedRequests.Remove(seq);
                }

                break;
            default:
                break;
        }
    }

    /// <inheritdoc />
    public DriverActivity Activity()
    {
        var (last, open) = TrafficState();
        return new DriverActivity(last, open);
    }

    /// <summary>通信の最後の動きの時刻と、答えの返っていない要求（長いポーリングを除く）の数。</summary>
    private (DateTimeOffset LastActivity, int Open) TrafficState()
    {
        lock (_gate)
        {
            CatchUp();
            return (_lastActivity, _openRequests.Count);
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private ControlFact Control(ControlAction action, bool ok, string detail, long? controlSeq, JsonNode? data)
    {
        lock (_gate)
        {
            CatchUp();
            var lastTraffic = Math.Max(1, _interpreter.LastRawSeq);
            var fact = new ControlFact
            {
                Seq = _interpreter.Allocate(),
                At = DateTimeOffset.UtcNow,
                Origin = controlSeq is { } seq and > 0 ? FactOrigin.At(RawStreams.Control, seq) : FactOrigin.At(RawStreams.Traffic, lastTraffic),
                Action = action,
                Ok = ok,
                Detail = detail,
                Data = data,
            };
            _facts.Add(fact);
            return fact;
        }
    }

    private void Require(string capability)
    {
        if (!Declaration.Has(capability))
        {
            throw new CustosException($"{capability} を宣言していません（テスト用API がない）");
        }
    }

    private Fact WithUser(Fact fact)
    {
        switch (fact)
        {
            case ConnectionFact { User: null } connection when (connection.AppId ?? _interpreter.AppIds.GetValueOrDefault(connection.Connection)) is { } appId && UserOf(appId) is { } user:
                return connection with { User = user };
            case MessageFact { User: null } message when _interpreter.AppIds.GetValueOrDefault(message.Connection) is { } appId && UserOf(appId) is { } user:
                return message with { User = user };
            default:
                return fact;
        }
    }

    private string? UserOf(string appId)
    {
        lock (_users)
        {
            return _users.GetValueOrDefault(appId);
        }
    }

    private void RememberUser(string appId, DriverUser user)
    {
        lock (_users)
        {
            if (_users.TryGetValue(appId, out var known) && known == user.Name)
            {
                return;
            }

            _users[appId] = user.Name;
            var line = new JsonObject { ["app_id"] = appId, ["user"] = user.Name, ["via"] = user.Via, ["at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) };
            File.AppendAllText(_usersPath, line.ToJsonString() + "\n", new UTF8Encoding(false));
        }
    }

    private void LoadUsers()
    {
        if (!File.Exists(_usersPath))
        {
            return;
        }

        foreach (var line in File.ReadAllLines(_usersPath))
        {
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj && obj["app_id"]?.GetValue<string>() is { } appId && obj["user"]?.GetValue<string>() is { } name)
                {
                    _users[appId] = name;
                }
            }
            catch (JsonException)
            {
                // 書きかけの行は読まない
            }
        }
    }

    private static JsonObject ToObject(IReadOnlyDictionary<string, string> values)
    {
        var obj = new JsonObject();
        foreach (var pair in values)
        {
            obj[pair.Key] = pair.Value;
        }

        return obj;
    }

    private static string Excerpt(string? text) => text == null ? string.Empty : text.Length > 200 ? text[..200] : text;
}
