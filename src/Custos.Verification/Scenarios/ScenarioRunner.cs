using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Results;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Verification.State;

namespace Custos.Verification.Scenarios;

/// <summary>
/// シナリオを検証環境で実行する。利用者の操作（接続、送信、ボット、壊れた形、切断）はドライバの契約で行い、
/// 画面の操作、DB の問い合わせ、管理側の操作（完了待ち、リセット、スナップショット、異常の注入、再起動）は基盤で行う。
/// 「届くまで待つ」と「誰の手番か」は、ドライバの事実（その利用者あての送受信）で判断する（クライアントが受け取ったものは読まない）。
/// </summary>
public sealed class ScenarioRunner
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);
    private readonly IPlatform _platform;
    private readonly Run? _run;
    private readonly Action<string> _log;
    private readonly Dictionary<string, JsonNode?> _variables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _cursors = new(StringComparer.Ordinal);

    /// <summary>利用者が接続したときの、最後の事実の通し番号（whose_turn の起点。wait では進めない）。</summary>
    private readonly Dictionary<string, long> _connectedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _userVia = new(StringComparer.Ordinal);
    private static string? _userAgent;

    /// <summary>
    /// スクリプトクライアントの既定のトランスポート。ポーリングから始めて WebSocket に切り替える（ブラウザの既定と同じ）。
    /// 環境変数 CUSTOS_CLIENT_TRANSPORT（polling、websocket、upgrade）で変えられる。
    /// </summary>
    public static string DefaultTransport { get; } = Environment.GetEnvironmentVariable("CUSTOS_CLIENT_TRANSPORT") ?? "upgrade";

    /// <summary>作る。run を渡すと、スクリーンショットなどの証拠をそこに書く。</summary>
    public ScenarioRunner(IPlatform platform, Run? run, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(platform);
        _platform = platform;
        _run = run;
        _log = log;
        _variables["run"] = JsonValue.Create(Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3)));
        _variables["public_url"] = JsonValue.Create(PublicUrl.ToString().TrimEnd('/'));
    }

    private Uri PublicUrl => _platform.Foundation.PublicUrl ?? throw new CustosException("利用者側から見たアプリの入口がありません");

    /// <summary>変数。</summary>
    public IDictionary<string, JsonNode?> Variables => _variables;

    /// <summary>
    /// 通常のブラウザと同じヘッダー（段階0の指示書 制約5）。ユーザーエージェントは、ブラウザの部品が使う値と同じにする。
    /// </summary>
    public async Task<JsonObject> BrowserLikeHeadersAsync(CancellationToken cancellationToken)
    {
        if (_userAgent == null)
        {
            var cache = Path.Combine(_platform.Workspace.ComposeDir, _platform.Config.Environment.Project, "user-agent.txt");
            if (File.Exists(cache))
            {
                _userAgent = File.ReadAllText(cache).Trim();
            }
            else
            {
                var browser = await _platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
                var info = await browser.CallObjectAsync("browser.info", [], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                _userAgent = info["user_agent"]?.GetValue<string>() ?? "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";
                Directory.CreateDirectory(Path.GetDirectoryName(cache) ?? _platform.Workspace.ComposeDir);
                File.WriteAllText(cache, _userAgent);
            }
        }

        var origin = PublicUrl.GetLeftPart(UriPartial.Authority);
        return new JsonObject
        {
            ["User-Agent"] = _userAgent,
            ["Origin"] = origin,
            ["Accept-Language"] = "ja,en-US;q=0.9,en;q=0.8",
            ["Pragma"] = "no-cache",
            ["Cache-Control"] = "no-cache",
        };
    }

    /// <summary>シナリオを実行する。</summary>
    public async Task<ScenarioResult> RunAsync(Scenario scenario, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        foreach (var pair in scenario.Variables)
        {
            _variables.TryAdd(pair.Key, pair.Value?.DeepClone());
        }

        var stopwatch = Stopwatch.StartNew();
        var results = new List<StepResult>();
        string? error = null;
        for (var i = 0; i < scenario.Steps.Count; i++)
        {
            var step = scenario.Steps[i];
            var stepWatch = Stopwatch.StartNew();
            try
            {
                var args = (JsonObject?)Scenario.Substitute(step.Args, _variables) ?? [];
                var (ok, detail, data) = await ExecuteAsync(step.Kind, args, cancellationToken).ConfigureAwait(false);
                results.Add(new StepResult(i, step.Kind, ok, Math.Round(stepWatch.Elapsed.TotalMilliseconds, 1), detail, data));
                if (!ok)
                {
                    error = $"手順 {i + 1}（{step.Kind}、{step.Line} 行目）：{detail}";
                    break;
                }
            }
            catch (Exception e) when (e is CustosException or TimeoutException or InvalidOperationException or System.Text.Json.JsonException or KeyNotFoundException or FormatException)
            {
                results.Add(new StepResult(i, step.Kind, false, Math.Round(stepWatch.Elapsed.TotalMilliseconds, 1), e.Message, null));
                error = $"手順 {i + 1}（{step.Kind}、{step.Line} 行目）：{e.Message}";
                break;
            }
        }

        var variables = _variables.ToDictionary(p => p.Key, p => p.Value?.DeepClone(), StringComparer.Ordinal);
        return new ScenarioResult(scenario.Name, error == null, error, results, variables, Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1));
    }

    /// <summary>利用者（シナリオの via：attacker なら攻撃役の部品、ほかは正直な利用者の部品。一度決めたら覚える）。</summary>
    private DriverUser UserFor(string user, string? via)
    {
        var target = via ?? (_userVia.TryGetValue(user, out var known) ? known : "client");
        _userVia[user] = target;
        return new DriverUser(user, target == "attacker" ? DriverUser.Attacker : DriverUser.Honest);
    }

    /// <summary>いまの最後の事実の通し番号。</summary>
    private long LastFactSeq()
    {
        var facts = _platform.Driver.Facts(0);
        return facts.Count == 0 ? 0 : facts[^1].Seq;
    }

    private static Dictionary<string, string> ToStrings(JsonObject headers) =>
        headers.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value is JsonValue v && v.TryGetValue<string>(out var text) ? text : p.Value?.ToJsonString() ?? string.Empty, StringComparer.Ordinal);

    private static JsonObject EventJson(MessageFact message) => new()
    {
        ["seq"] = message.Seq,
        ["ts"] = message.At.ToString("O", CultureInfo.InvariantCulture),
        ["event"] = message.Name,
        ["args"] = message.Payload?.DeepClone(),
    };

    private async Task<(bool Ok, string Detail, JsonNode? Data)> ExecuteAsync(string kind, JsonObject args, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case "connect":
            case "reconnect":
                {
                    var user = Str(args, "user");
                    var driverUser = UserFor(user, OptStr(args, "via"));
                    var headers = await BrowserLikeHeadersAsync(cancellationToken).ConfigureAwait(false);
                    if (args["headers"] is JsonObject extra)
                    {
                        foreach (var pair in extra)
                        {
                            headers[pair.Key] = pair.Value?.DeepClone();
                        }
                    }

                    var url = OptStr(args, "url") is { } given ? new Uri(given) : null;

                    // 届くまで待つ（wait）と whose_turn の起点：リセットの後、この利用者が最初に接続したとき。いままでのクライアントは、利用者ごとの
                    // 受け取りの記録を最初の接続で作り、つなぎ直しても同じ記録に足していた（リセットの users.clear で消える）
                    var firstConnect = LastFactSeq();
                    _cursors.TryAdd(user, firstConnect);
                    _connectedAt.TryAdd(user, firstConnect);
                    var result = await _platform.Driver.OpenAsync(driverUser, new OpenOptions(Transport: OptStr(args, "transport") ?? DefaultTransport, Headers: ToStrings(headers), Url: url, Timeout: TimeSpan.FromSeconds(15)), cancellationToken).ConfigureAwait(false);
                    if (OptStr(args, "save_socket_id") is { } name)
                    {
                        _variables[name] = result.AppId == null ? null : JsonValue.Create(result.AppId);
                    }

                    var data = new JsonObject { ["user"] = user, ["socket_id"] = result.AppId, ["connected"] = result.Connected };
                    return (true, $"{user} が接続しました（{result.AppId}）", data);
                }

            case "emit":
                {
                    var user = Str(args, "user");
                    var driverUser = UserFor(user, OptStr(args, "via"));
                    var ack = args["ack"]?.GetValue<bool>() == true || args["save"] != null;
                    var remember = args["remember"] is JsonObject r ? ToStrings(r) : null;
                    var timeout = TimeSpan.FromMilliseconds(args["timeout_ms"]?.GetValue<long>() ?? 10000);
                    var input = new DriverInput(ack ? MessageChannel.Request : MessageChannel.Event, Str(args, "event"), args["args"]?.DeepClone() ?? new JsonArray(), Remember: remember, Timeout: timeout);
                    var result = await _platform.Driver.SendAsync(driverUser, input, cancellationToken).ConfigureAwait(false);
                    if (result.Status != SendStatus.Sent)
                    {
                        return (false, $"{user} → {Str(args, "event")}：送れません（{result.Reason}）", null);
                    }

                    if (args["save"] is JsonObject save && result.Reply is JsonArray ackArgs)
                    {
                        foreach (var pair in save)
                        {
                            var values = Json.SelectPath(ackArgs, pair.Value?.GetValue<string>() ?? "$");
                            _variables[pair.Key] = values.Count > 0 ? values[0]?.DeepClone() : null;
                        }
                    }

                    return (true, $"{user} → {Str(args, "event")}", result.Reply?.DeepClone());
                }

            case "emit_concurrent":
                {
                    var items = args["items"] as JsonArray ?? [];
                    var list = items.OfType<JsonObject>()
                        .Select(item => (new DriverUser(Str(item, "user")), new DriverInput(MessageChannel.Event, Str(item, "event"), item["args"]?.DeepClone() ?? new JsonArray())))
                        .ToList();
                    await _platform.Driver.SendConcurrentAsync(list, cancellationToken).ConfigureAwait(false);
                    return (true, $"{items.Count} 件を同時に送りました", null);
                }

            case "remember":
                {
                    var user = Str(args, "user");
                    var driverUser = UserFor(user, OptStr(args, "via"));
                    var value = args["value"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : args["value"]?.ToJsonString() ?? string.Empty;
                    await _platform.Driver.RememberAsync(driverUser, Str(args, "key"), value, cancellationToken).ConfigureAwait(false);
                    return (true, $"{user} に {Str(args, "key")} を覚えさせました", null);
                }

            case "wait":
                {
                    var user = Str(args, "user");
                    UserFor(user, OptStr(args, "via"));
                    var since = args["since"]?.GetValue<long>() ?? _cursors.GetValueOrDefault(user);
                    var eventName = OptStr(args, "event");
                    var matchPath = OptStr(args, "match_path");
                    var matchValue = args["match_value"];
                    var deadline = Stopwatch.StartNew();
                    var timeout = TimeSpan.FromMilliseconds(args["timeout_ms"]?.GetValue<long>() ?? 10000);
                    MessageFact? found = null;
                    while (true)
                    {
                        // その利用者あてに、起点より後に届いた知らせ（名前、中身の路と値が合うもの）
                        found = _platform.Driver.Facts(since).Messages().FirstOrDefault(m =>
                            m.Direction == MessageDirection.FromApp && m.User == user && m.IsNamed()
                            && (eventName == null || m.Name == eventName)
                            && (matchPath == null || (Json.SelectPath(m.Payload, matchPath) is { Count: > 0 } values && FactJson.Same(values[0], matchValue))));
                        if (found != null || deadline.Elapsed >= timeout)
                        {
                            break;
                        }

                        await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                    }

                    if (found != null)
                    {
                        _cursors[user] = found.Seq;
                        if (args["save"] is JsonObject save)
                        {
                            foreach (var pair in save)
                            {
                                var values = Json.SelectPath(found.Payload, pair.Value?.GetValue<string>() ?? "$");
                                _variables[pair.Key] = values.Count > 0 ? values[0]?.DeepClone() : null;
                            }
                        }
                    }

                    var optional = args["optional"]?.GetValue<bool>() == true;
                    return (found != null || optional, found != null ? $"{user} が {eventName} を受け取りました" : $"{user} に {eventName} が届きませんでした", found == null ? null : EventJson(found));
                }

            case "bot":
                {
                    var users = (args["users"] as JsonArray ?? []).Select(u => u?.GetValue<string>() ?? string.Empty).ToList();
                    var via = UserFor(users.FirstOrDefault() ?? "bot", OptStr(args, "via")).Via;
                    var protocol = BotProtocolLoader.Load(_platform.Workspace);
                    var result = await _platform.Driver.PlayBotAsync(via, new JsonObject
                    {
                        ["users"] = new JsonArray(users.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()),
                        ["protocol"] = protocol,
                        ["policy"] = OptStr(args, "policy") ?? "random",
                        ["seed"] = args["seed"]?.DeepClone() ?? 1,
                        ["max_moves"] = args["max_moves"]?.DeepClone() ?? 0,
                        ["timeout_ms"] = args["timeout_ms"]?.DeepClone() ?? 180000,
                        ["think_ms"] = args["think_ms"]?.DeepClone() ?? 0,
                        ["stall_ms"] = args["stall_ms"]?.DeepClone() ?? 0,
                        ["prefer"] = args["prefer"]?.DeepClone(),
                    }, cancellationToken).ConfigureAwait(false);
                    if (OptStr(args, "save") is { } name)
                    {
                        _variables[name] = result.DeepClone();
                    }

                    var expectEnd = args["until"]?.GetValue<string>() == "end";
                    var stop = result["stop_reason"]?.GetValue<string>();
                    var ok = !expectEnd || stop == "all_finished";
                    return (ok, $"ボットが {result["moves"]} 手を打ちました（{stop}）", result);
                }

            case "settle":
                {
                    var result = await _platform.SettleAsync(
                        TimeSpan.FromMilliseconds(args["quiet_ms"]?.GetValue<long>() ?? 500),
                        TimeSpan.FromMilliseconds(args["timeout_ms"]?.GetValue<long>() ?? 15000),
                        cancellationToken).ConfigureAwait(false);
                    return (result.Settled || args["optional"]?.GetValue<bool>() == true, result.Detail, null);
                }

            case "sleep":
                await Task.Delay(TimeSpan.FromMilliseconds(args["ms"]?.GetValue<long>() ?? 100), cancellationToken).ConfigureAwait(false);
                return (true, "待ちました", null);

            case "expect":
                return await ExpectAsync(args, cancellationToken).ConfigureAwait(false);

            case "disconnect":
                {
                    var user = Str(args, "user");
                    await _platform.Driver.CloseAsync(UserFor(user, OptStr(args, "via")), forget: false, cancellationToken).ConfigureAwait(false);
                    return (true, $"{user} が切断しました", null);
                }

            case "raw_connect":
                {
                    var headers = await BrowserLikeHeadersAsync(cancellationToken).ConfigureAwait(false);
                    var extra = new Dictionary<string, string>(StringComparer.Ordinal) { ["connect_namespace"] = args["connect_namespace"]?.GetValue<bool>() == false ? "false" : "true" };
                    var result = await _platform.Driver.OpenAsync(new DriverUser(Str(args, "name"), DriverUser.Attacker), new OpenOptions(Transport: OptStr(args, "transport") ?? DefaultTransport, Headers: ToStrings(headers), Raw: true, Extra: extra), cancellationToken).ConfigureAwait(false);
                    return (true, $"生のクライアント {Str(args, "name")} が接続しました", new JsonObject { ["sid"] = result.Connection, ["state"] = result.Detail });
                }

            case "raw_send":
                {
                    var raw = new DriverRawInput(OptStr(args, "text"), OptStr(args, "binary_b64"));
                    var result = await _platform.Driver.SendAsync(new DriverUser(Str(args, "name"), DriverUser.Attacker), new DriverInput(MessageChannel.Frame, null, null, Raw: raw), cancellationToken).ConfigureAwait(false);
                    return (result.Status == SendStatus.Sent, result.Status == SendStatus.Sent ? "送りました" : "送れません：" + result.Reason, null);
                }

            case "raw_close":
                {
                    await _platform.Driver.CloseAsync(new DriverUser(Str(args, "name"), DriverUser.Attacker), forget: false, cancellationToken).ConfigureAwait(false);
                    return (true, "閉じました", null);
                }

            case "browser_open":
                {
                    var browser = await _platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
                    var result = await browser.CallObjectAsync("page.open", new JsonObject { ["page"] = OptStr(args, "page") ?? "main", ["url"] = OptStr(args, "url") ?? PublicUrl.ToString() }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                    return (true, $"画面を開きました（{result["url"]}）", result);
                }

            case "browser_fill":
            case "browser_click":
            case "browser_wait":
            case "browser_read":
            case "browser_eval":
                {
                    var browser = await _platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
                    var method = kind switch
                    {
                        "browser_fill" => "page.fill",
                        "browser_click" => "page.click",
                        "browser_wait" => "page.wait_for",
                        "browser_read" => "page.read",
                        _ => "page.eval",
                    };
                    var parameters = (JsonObject)args.DeepClone();
                    parameters["page"] = OptStr(args, "page") ?? "main";
                    parameters.Remove("save");
                    var result = await browser.CallObjectAsync(method, parameters, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                    if (OptStr(args, "save") is { } name)
                    {
                        _variables[name] = (result["value"] ?? result["result"])?.DeepClone();
                    }

                    var ok = kind != "browser_wait" || result["found"]?.GetValue<bool>() == true || args["optional"]?.GetValue<bool>() == true;
                    return (ok, $"{method}：{result.ToJsonString()}", result);
                }

            case "browser_screenshot":
                {
                    var browser = await _platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
                    var result = await browser.CallObjectAsync("page.screenshot", new JsonObject { ["page"] = OptStr(args, "page") ?? "main" }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
                    var bytes = Convert.FromBase64String(result["png_b64"]?.GetValue<string>() ?? string.Empty);
                    var name = OptStr(args, "name") ?? "screenshot-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
                    string? path = null;
                    if (_run != null)
                    {
                        path = _run.WriteBytes($"screenshots/{name}.png", bytes);
                    }

                    return (true, $"スクリーンショット {name}（{bytes.Length} バイト）", new JsonObject { ["path"] = path, ["bytes"] = bytes.Length });
                }

            case "set":
                foreach (var pair in args)
                {
                    _variables[pair.Key] = pair.Value?.DeepClone();
                }

                return (true, "変数を設定しました", null);

            case "include":
                {
                    var file = Path.Combine(_platform.Workspace.VerifyRepo, "scenarios", Str(args, "file"));
                    var inner = Scenario.Load(file);
                    var result = await RunAsync(inner, cancellationToken).ConfigureAwait(false);
                    return (result.Ok, result.Error ?? $"{inner.Name} を実行しました", null);
                }

            case "reset":
                {
                    var result = await _platform.ResetAsync(OptStr(args, "snapshot") ?? "initial", false, cancellationToken).ConfigureAwait(false);
                    _cursors.Clear();
                    _connectedAt.Clear();
                    return (result["matches"]?.GetValue<bool>() == true, result.ToJsonString(), result);
                }

            case "snapshot":
                {
                    var info = await _platform.Foundation.SnapshotSaveAsync(Str(args, "name"), true, cancellationToken).ConfigureAwait(false);
                    return (true, $"スナップショット {info.Name}", null);
                }

            case "drop_connections":
                await _platform.Foundation.DropConnectionsAsync().ConfigureAwait(false);
                return (true, "プロキシで接続を切りました", null);

            case "fault":
                {
                    await _platform.Foundation.SetFaultRulesAsync(args["rules"] as JsonArray ?? [], cancellationToken).ConfigureAwait(false);
                    return (true, "プロキシの規則を変えました", null);
                }

            case "restart_app":
                {
                    await _platform.Foundation.RestartAppAsync(cancellationToken).ConfigureAwait(false);
                    return (true, "アプリを再起動しました", null);
                }

            case "clock":
                {
                    var command = new ClockCommand(Str(args, "action"), args["ms"]?.GetValue<long>(), args["epoch_ms"]?.GetValue<long>());
                    var result = await _platform.Driver.ClockAsync(command, cancellationToken).ConfigureAwait(false);
                    return (result.Ok, result.Data?.ToJsonString() ?? result.Detail ?? string.Empty, result.Data?.DeepClone());
                }

            case "whose_turn":
                {
                    // 選択を求められている利用者を探す（最後に届いたイベントが、bot.yaml の choice_event である人）。
                    // save_current と save_other に、選択する人とそれ以外の人を入れる（局面の準備で、送り手の種類を決めるのに使う）
                    var users = (args["users"] as JsonArray ?? []).Select(u => u?.GetValue<string>() ?? string.Empty).ToList();
                    var choiceEvent = BotProtocolLoader.Load(_platform.Workspace)["choice_event"]?.GetValue<string>() ?? string.Empty;
                    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(args["timeout_ms"]?.GetValue<long>() ?? 15000);
                    while (DateTimeOffset.UtcNow < deadline)
                    {
                        var choosers = new List<string>();
                        var messages = _platform.Driver.Facts(0).Messages().Where(m => m.IsNamed()).ToList();
                        foreach (var user in users)
                        {
                            UserFor(user, OptStr(args, "via"));

                            // まだ答えていない選択の要求がある人（最後に送った後に、選択の要求が届いている人）。起点は接続したとき
                            // （wait で読み進めた位置ではない。いままでのクライアントの last_emit_seq と同じく、送った後に届いたものはすべて見る）
                            var from = _connectedAt.GetValueOrDefault(user);
                            var lastEmit = messages.Where(m => m.Seq > from && m.Direction == MessageDirection.ToApp && m.User == user).Select(m => m.Seq).DefaultIfEmpty(from).Max();
                            if (messages.Any(m => m.Seq > lastEmit && m.Direction == MessageDirection.FromApp && m.User == user && m.Name == choiceEvent))
                            {
                                choosers.Add(user);
                            }
                        }

                        if (choosers.Count == 1)
                        {
                            _variables[OptStr(args, "save_current") ?? "current"] = JsonValue.Create(choosers[0]);
                            var others = users.Where(u => u != choosers[0]).ToList();
                            _variables[OptStr(args, "save_other") ?? "other"] = others.Count > 0 ? JsonValue.Create(others[0]) : null;
                            return (true, $"選択するのは {choosers[0]}", null);
                        }

                        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    }

                    return (false, "選択を求められている利用者が1人に決まりませんでした", null);
                }

            case "query":
                {
                    // 管理側からの読み取り専用の問い合わせ（フレームワークのシナリオだけで使う。探索AIのレポートには使わせない）
                    var result = await _platform.Foundation.QueryAsync(Str(args, "sql"), cancellationToken).ConfigureAwait(false);
                    var rows = result["rows"] as JsonArray ?? [];
                    if (args["save"] is JsonObject save)
                    {
                        foreach (var pair in save)
                        {
                            var values = Json.SelectPath(rows, pair.Value?.GetValue<string>() ?? "$");
                            _variables[pair.Key] = values.Count > 0 ? values[0]?.DeepClone() : null;
                        }
                    }

                    long? expectRows = args["rows"] is JsonValue rowsValue && double.TryParse(rowsValue.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rowsNumber) ? (long)rowsNumber : null;
                    var ok = expectRows == null || rows.Count == expectRows;
                    return (ok, $"{rows.Count} 行{(ok ? string.Empty : $"（期待 {expectRows} 行）")}", rows);
                }

            case "assert":
                {
                    if (args["equals"] is JsonArray pair && pair.Count == 2)
                    {
                        var ok = JsonNode.DeepEquals(Normalize(pair[0]), Normalize(pair[1]));
                        return (ok, $"{pair[0]?.ToJsonString()} {(ok ? "=" : "≠")} {pair[1]?.ToJsonString()}", null);
                    }

                    if (args["contains"] is JsonArray contains && contains.Count == 2)
                    {
                        var haystack = contains[0] is JsonValue hv && hv.TryGetValue<string>(out var h) ? h : contains[0]?.ToJsonString() ?? string.Empty;
                        var needle = contains[1] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : contains[1]?.ToJsonString() ?? string.Empty;
                        var ok = haystack.Contains(needle, StringComparison.Ordinal);
                        return (ok, $"{(ok ? "含む" : "含まない")}：{needle}", null);
                    }

                    if (args["not_null"] is { } value)
                    {
                        var ok = value is not null && !(value is JsonValue jv && jv.TryGetValue<string>(out var str) && str.Length == 0);
                        return (ok, ok ? "値があります" : "値がありません", null);
                    }

                    return (false, "assert には equals、contains、not_null のどれかを書いてください", null);
                }

            default:
                return (false, $"知らない手順です：{kind}", null);
        }
    }

    private async Task<(bool Ok, string Detail, JsonNode? Data)> ExpectAsync(JsonObject args, CancellationToken cancellationToken)
    {
        var keyName = Str(args, "state");
        if (!_platform.Config.State.Keys.TryGetValue(keyName, out var key))
        {
            return (false, $"state.yaml にないキーです：{keyName}", null);
        }

        var reader = new StateReader(_platform);
        IAgentSession? browser = key.Source is DomSource ? await _platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false) : null;
        var results = await reader.ReadAsync([key], browser, OptStr(args, "page") ?? "main", cancellationToken).ConfigureAwait(false);
        var result = results[0];
        if (!result.Ok)
        {
            return (false, result.Error ?? "読めませんでした", null);
        }

        var entity = OptStr(args, "entity");
        var values = entity == null ? result.Values : result.Values.Where(v => v.Entity == entity).ToList();
        if (args["count"] is JsonValue countValue && countValue.TryGetValue<long>(out var count) && values.Count != count)
        {
            return (false, $"{keyName} の値の数が {values.Count} です（期待 {count}）", null);
        }

        if (args["equals"] is { } expected)
        {
            var ok = values.Count > 0 && values.All(v => JsonNode.DeepEquals(v.Value, expected));
            return (ok, $"{keyName} = {string.Join(", ", values.Select(v => v.Value?.ToJsonString()))}（期待 {expected.ToJsonString()}）", null);
        }

        if (args["min"] is JsonValue minValue && minValue.TryGetValue<double>(out var min))
        {
            var ok = values.Count > 0 && values.All(v => v.Value is JsonValue n && n.TryGetValue<double>(out var d) && d >= min);
            return (ok, $"{keyName} = {string.Join(", ", values.Select(v => v.Value?.ToJsonString()))}（期待 {min} 以上）", null);
        }

        if (args["exists"] is JsonValue existsValue && existsValue.TryGetValue<bool>(out var exists))
        {
            return (values.Count > 0 == exists, $"{keyName} の値は {values.Count} 件", null);
        }

        return (true, $"{keyName} を読みました（{values.Count} 件）", null);
    }

    /// <summary>比べるために、数値の文字列は数値にする（DB の値と画面の値を比べるため）。</summary>
    private static JsonNode? Normalize(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? JsonValue.Create(number)
            : node is JsonValue n && n.GetValueKind() == System.Text.Json.JsonValueKind.Number ? JsonValue.Create(n.GetValue<double>()) : node?.DeepClone();

    private static string Str(JsonObject args, string name) =>
        OptStr(args, name) ?? throw new CustosException($"{name} がありません");

    private static string? OptStr(JsonObject args, string name) =>
        args[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>検証用リポジトリの scenarios/bot.yaml（ボットの約束事）を読む。</summary>
public static class BotProtocolLoader
{
    /// <summary>読んで、client の bot.play に渡す形にする。</summary>
    public static JsonObject Load(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var path = Path.Combine(workspace.VerifyRepo, "scenarios", "bot.yaml");
        if (!File.Exists(path))
        {
            throw new CustosException($"ボットの約束事がありません：{path}");
        }

        var errors = new ConfigErrors();
        var root = YamlDocument.Parse(File.ReadAllText(path), "bot.yaml", errors);
        if (root == null || errors.Any)
        {
            throw new CustosException("bot.yaml を読めません：" + string.Join("; ", errors.Items));
        }

        var node = Scenario.ToJson(root) as JsonObject ?? throw new CustosException("bot.yaml はマッピングで書いてください");
        node.Remove("version");
        return node;
    }
}
