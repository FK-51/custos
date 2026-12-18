using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Custos.Verification.TestApi;

/// <summary>検査1つの結果。Status は passed、failed、skipped（実行できず）、not_applicable（宣言していない能力など、対象外）。</summary>
public sealed record TestApiItem(string Id, string Title, string Status, string Detail, IReadOnlyList<TestApiExchange> Exchanges);

/// <summary>送った要求と返った応答（証拠）。Status が 0 なら、つながらなかった（Error に理由）。</summary>
public sealed record TestApiExchange(string Method, Uri Url, string? RequestBody, int Status, string ResponseBody, double ElapsedMs, string? Error);

/// <summary>
/// アプリの中の部品（テスト用API、設計書 第14.6節、第14.8節、第14.9節）の自己検査。プロトコルにもドライバにも依らず、HTTP と JSON の契約だけを見る。
/// 検証環境（custos up）がなくても回るので、アプリに合うドライバがまだない段階で、アプリ側の実装を確かめるのに使う（docs/agents/adapter.md 第5.1節）。
/// 検証環境での適合テスト（A-1、A-5、B-2、B-3、D-3、E-5）の代わりではない。そちらは処理中の要求を実際に起こして完了待ちを確かめる。
/// </summary>
public sealed class TestApiChecker
{
    /// <summary>テスト用API の口（設計書 第14.6節の表）。本番との一致の検査で、すべてが存在しないパスと同じ応答になることを見る。</summary>
    public static readonly IReadOnlyList<(string Method, string Path)> Endpoints =
    [
        ("GET", "/__verify/capabilities"),
        ("POST", "/__verify/settle"),
        ("GET", "/__verify/clock"),
        ("POST", "/__verify/clock"),
        ("GET", "/__verify/seed"),
        ("POST", "/__verify/seed"),
        ("POST", "/__verify/reset"),
        ("GET", "/__verify/faults"),
        ("POST", "/__verify/faults"),
    ];

    /// <summary>宣言してよい能力の名前（設計書 第14.6節）。</summary>
    public static readonly IReadOnlyList<string> KnownCapabilities = ["settle", "clock", "seed", "reset", "faults"];

    private readonly HttpClient _http;
    private readonly Uri _management;
    private readonly Uri? _public;
    private readonly Uri? _production;
    private readonly Action<string> _log;

    /// <summary>management はテスト用ビルドの管理用の口、publicUrl はテスト用ビルドの公開の口、production は本番用ビルドの公開の口（なければ null）。</summary>
    public TestApiChecker(HttpClient http, Uri management, Uri? publicUrl, Uri? production, Action<string> log)
    {
        _http = http;
        _management = management;
        _public = publicUrl;
        _production = production;
        _log = log;
    }

    /// <summary>T-1〜T-6 を順に回す。</summary>
    public async Task<IReadOnlyList<TestApiItem>> RunAsync(CancellationToken cancellationToken)
    {
        var items = new List<TestApiItem>();
        var (declaration, t1) = await CapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        items.Add(Logged(t1));
        items.Add(Logged(await SettleAsync(declaration, cancellationToken).ConfigureAwait(false)));
        items.Add(Logged(await DeclaredAsync(declaration, cancellationToken).ConfigureAwait(false)));
        items.Add(Logged(await MalformedAsync(declaration, cancellationToken).ConfigureAwait(false)));
        items.Add(Logged(_public == null
            ? new TestApiItem("T-5", PublicTitle, "skipped", "--public-url を渡していないので実行できず", [])
            : await HiddenAsync("T-5", PublicTitle, _public, cancellationToken).ConfigureAwait(false)));
        items.Add(Logged(_production == null
            ? new TestApiItem("T-6", ProductionTitle, "skipped", "--prod-url を渡していないので実行できず（本番用ビルドを起動して渡す）", [])
            : await HiddenAsync("T-6", ProductionTitle, _production, cancellationToken).ConfigureAwait(false)));
        return items;
    }

    private const string PublicTitle = "テスト用ビルドの公開の口に /__verify/* が出ていない";
    private const string ProductionTitle = "本番用ビルドで /__verify/* が存在しないパスと同じ応答";

    /// <summary>全体の合否：failed があれば failed、すべて passed か対象外なら passed、実行できない検査があれば incomplete。</summary>
    public static string Overall(IReadOnlyList<TestApiItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Any(i => i.Status == "failed"))
        {
            return "failed";
        }

        return items.Any(i => i.Status == "skipped") ? "incomplete" : "passed";
    }

    private TestApiItem Logged(TestApiItem item)
    {
        _log($"{item.Id} {item.Status}：{item.Title}（{item.Detail}）");
        return item;
    }

    private async Task<(JsonObject? Declaration, TestApiItem Item)> CapabilitiesAsync(CancellationToken cancellationToken)
    {
        const string title = "能力の宣言が読めて、プロトコルの版が互換";
        var exchange = await SendAsync("GET", _management, "/__verify/capabilities", null, cancellationToken).ConfigureAwait(false);
        var problems = new List<string>();
        var body = ParseObject(exchange);
        if (exchange.Status != 200 || body == null)
        {
            return (null, new TestApiItem("T-1", title, "failed", exchange.Status == 0 ? $"つながらない：{exchange.Error}" : $"200 の JSON の object が返らない（{exchange.Status}）", [exchange]));
        }

        var version = Text(body, "protocol_version");
        if (version == null || !version.StartsWith("0.", StringComparison.Ordinal))
        {
            problems.Add($"protocol_version が互換でない（{version ?? "なし"}。いまは 0.x）");
        }

        if (Text(body, "role") != "server")
        {
            problems.Add("role が server でない");
        }

        if (Text(body, "implementation") == null)
        {
            problems.Add("implementation（実装の名前）がない");
        }

        if (body["capabilities"] is not JsonObject capabilities)
        {
            problems.Add("capabilities が object でない");
        }
        else
        {
            foreach (var (name, value) in capabilities)
            {
                if (!KnownCapabilities.Contains(name, StringComparer.Ordinal))
                {
                    problems.Add($"知らない能力：{name}（使えるもの：{string.Join("、", KnownCapabilities)}）");
                }

                if (value is not JsonValue v || !v.TryGetValue(out string? _))
                {
                    problems.Add($"能力 {name} の版が文字列でない");
                }
            }

            if (capabilities.ContainsKey("faults") && body["faults"] is not JsonArray)
            {
                problems.Add("faults を宣言しているのに、faults（異常の名前の一覧）がない");
            }
        }

        var declared = body["capabilities"] is JsonObject c ? string.Join("、", c.Select(p => p.Key)) : "なし";
        return (body, new TestApiItem("T-1", title, problems.Count == 0 ? "passed" : "failed", problems.Count == 0 ? $"版 {version}、宣言：{declared}" : string.Join("。", problems), [exchange]));
    }

    private async Task<TestApiItem> SettleAsync(JsonObject? declaration, CancellationToken cancellationToken)
    {
        const string title = "完了待ちが、静かな時間を待ってから settled を返す";
        if (declaration != null && !Declared(declaration, "settle"))
        {
            return new TestApiItem("T-2", title, "failed", "settle を宣言していない（Web では完了待ちはほぼ必須。設計書 第14.6節）", []);
        }

        const int quietMs = 300;
        var exchanges = new List<TestApiExchange>();
        var problems = new List<string>();
        var exchange = await SendAsync("POST", _management, "/__verify/settle", $"{{\"quiet_ms\":{quietMs},\"timeout_ms\":10000}}", cancellationToken).ConfigureAwait(false);
        exchanges.Add(exchange);
        var body = ParseObject(exchange);
        if (exchange.Status != 200 || body == null)
        {
            return new TestApiItem("T-2", title, "failed", exchange.Status == 0 ? $"つながらない：{exchange.Error}" : $"200 の JSON が返らない（{exchange.Status}）", exchanges);
        }

        if (body["settled"]?.GetValueKind() != JsonValueKind.True)
        {
            problems.Add("settled が true でない");
        }

        var waited = Number(body, "waited_ms");
        var quietFor = Number(body, "quiet_for_ms");
        if (waited == null)
        {
            problems.Add("waited_ms がない");
        }

        // 静かな時間を待たずに返す実装を捕まえる：quiet_for_ms を返すなら quiet_ms 以上、返さないなら応答までの時間が quiet_ms 以上
        if (quietFor is { } q ? q < quietMs : exchange.ElapsedMs < quietMs)
        {
            problems.Add($"静かな時間（{quietMs}ms）を待たずに返した（quiet_for_ms {Format(quietFor)}、応答まで {Format(exchange.ElapsedMs)}ms）");
        }

        var tiny = await SendAsync("POST", _management, "/__verify/settle", "{\"quiet_ms\":0,\"timeout_ms\":1000}", cancellationToken).ConfigureAwait(false);
        exchanges.Add(tiny);
        if (tiny.Status != 200)
        {
            problems.Add($"quiet_ms 0 の settle が 200 でない（{tiny.Status}）");
        }

        // 公開の口の動きを数えているか：公開の口に要求を1つ送った直後の settle は、静かな時間をほぼまるごと待つはず
        var activity = string.Empty;
        if (_public != null)
        {
            var poke = await SendAsync("GET", _public, "/custos-activity-probe-" + Guid.NewGuid().ToString("N")[..8], null, cancellationToken).ConfigureAwait(false);
            var after = await SendAsync("POST", _management, "/__verify/settle", $"{{\"quiet_ms\":{quietMs},\"timeout_ms\":10000}}", cancellationToken).ConfigureAwait(false);
            exchanges.AddRange([poke, after]);
            if (poke.Status == 0)
            {
                problems.Add($"公開の口につながらない：{poke.Error}");
            }
            else if (after.Status != 200)
            {
                problems.Add($"公開の口の要求の後の settle が 200 でない（{after.Status}）");
            }
            else if (after.ElapsedMs < quietMs - 100)
            {
                problems.Add($"公開の口の要求の直後なのに、静かな時間（{quietMs}ms）を待たずに返した（{Format(after.ElapsedMs)}ms。公開の口の動きを数えていない）");
            }
            else
            {
                activity = $"、公開の口の要求の直後の settle は {Format(after.ElapsedMs)}ms 待った";
            }
        }

        return new TestApiItem("T-2", title, problems.Count == 0 ? "passed" : "failed",
            problems.Count == 0 ? $"waited_ms {Format(waited)}、quiet_for_ms {Format(quietFor)}{activity}（処理中の要求を待つことは、検証環境の B-2 で確かめる）" : string.Join("。", problems), exchanges);
    }

    private async Task<TestApiItem> DeclaredAsync(JsonObject? declaration, CancellationToken cancellationToken)
    {
        const string title = "宣言した能力（clock、seed、reset、faults）が契約どおりに動く";
        if (declaration == null)
        {
            return new TestApiItem("T-3", title, "skipped", "能力の宣言が読めないので実行できず", []);
        }

        var exchanges = new List<TestApiExchange>();
        var problems = new List<string>();
        var checkedNames = new List<string>();
        if (Declared(declaration, "clock"))
        {
            checkedNames.Add("clock");
            await ClockAsync(exchanges, problems, cancellationToken).ConfigureAwait(false);
        }

        if (Declared(declaration, "seed"))
        {
            checkedNames.Add("seed");
            await SeedAsync(exchanges, problems, cancellationToken).ConfigureAwait(false);
        }

        if (Declared(declaration, "reset"))
        {
            checkedNames.Add("reset");
            var reset = await SendAsync("POST", _management, "/__verify/reset", "{}", cancellationToken).ConfigureAwait(false);
            exchanges.Add(reset);
            if (reset.Status != 200 || ParseObject(reset)?["ok"]?.GetValueKind() != JsonValueKind.True)
            {
                problems.Add($"reset が 200 の {{\"ok\": true}} を返さない（{reset.Status}）");
            }
        }

        if (Declared(declaration, "faults"))
        {
            checkedNames.Add("faults");
            await FaultsAsync(declaration, exchanges, problems, cancellationToken).ConfigureAwait(false);
        }

        if (checkedNames.Count == 0)
        {
            return new TestApiItem("T-3", title, "not_applicable", "settle のほかに宣言した能力がない", exchanges);
        }

        return new TestApiItem("T-3", title, problems.Count == 0 ? "passed" : "failed",
            problems.Count == 0 ? $"確かめた能力：{string.Join("、", checkedNames)}" : string.Join("。", problems), exchanges);
    }

    private async Task ClockAsync(List<TestApiExchange> exchanges, List<string> problems, CancellationToken cancellationToken)
    {
        var freeze = await SendAsync("POST", _management, "/__verify/clock", "{\"action\":\"freeze\"}", cancellationToken).ConfigureAwait(false);
        exchanges.Add(freeze);
        var before = Number(ParseObject(freeze), "now");
        await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        var still = await SendAsync("GET", _management, "/__verify/clock", null, cancellationToken).ConfigureAwait(false);
        exchanges.Add(still);
        var after = Number(ParseObject(still), "now");
        var advance = await SendAsync("POST", _management, "/__verify/clock", "{\"action\":\"advance\",\"ms\":1000}", cancellationToken).ConfigureAwait(false);
        exchanges.Add(advance);
        var advanced = Number(ParseObject(advance), "now");
        var resume = await SendAsync("POST", _management, "/__verify/clock", "{\"action\":\"resume\"}", cancellationToken).ConfigureAwait(false);
        exchanges.Add(resume);
        if (freeze.Status != 200 || still.Status != 200 || advance.Status != 200 || resume.Status != 200)
        {
            problems.Add("clock の操作のどれかが 200 でない");
        }
        else if (before == null || after == null || advanced == null)
        {
            problems.Add("clock の状態に now（エポックからのミリ秒）がない");
        }
        else if (after.Value != before.Value)
        {
            problems.Add($"freeze の後に時計が進んだ（{Format(before)} → {Format(after)}）");
        }
        else if (Math.Abs(advanced.Value - before.Value - 1000) > 1)
        {
            problems.Add($"advance 1000 で時計が 1000ms 進まない（{Format(before)} → {Format(advanced)}）");
        }
    }

    private async Task SeedAsync(List<TestApiExchange> exchanges, List<string> problems, CancellationToken cancellationToken)
    {
        var first = await SendAsync("POST", _management, "/__verify/seed", "{\"seed\":42,\"sample\":5}", cancellationToken).ConfigureAwait(false);
        var second = await SendAsync("POST", _management, "/__verify/seed", "{\"seed\":42,\"sample\":5}", cancellationToken).ConfigureAwait(false);
        var other = await SendAsync("POST", _management, "/__verify/seed", "{\"seed\":43,\"sample\":5}", cancellationToken).ConfigureAwait(false);
        var restore = await SendAsync("POST", _management, "/__verify/seed", "{\"seed\":null}", cancellationToken).ConfigureAwait(false);
        exchanges.AddRange([first, second, other, restore]);
        var a = ParseObject(first)?["samples"]?.ToJsonString();
        var b = ParseObject(second)?["samples"]?.ToJsonString();
        var c = ParseObject(other)?["samples"]?.ToJsonString();
        if (first.Status != 200 || second.Status != 200 || other.Status != 200 || restore.Status != 200)
        {
            problems.Add("seed の操作のどれかが 200 でない");
        }
        else if (a == null || ParseObject(first)?["samples"] is not JsonArray { Count: 5 })
        {
            problems.Add("seed の sample 5 に、5つの samples が返らない");
        }
        else if (a != b)
        {
            problems.Add($"同じ種で同じ乱数が返らない（{a} と {b}）");
        }
        else if (a == c)
        {
            problems.Add($"違う種でも同じ乱数が返る（種が効いていない。{a}）");
        }
    }

    private async Task FaultsAsync(JsonObject declaration, List<TestApiExchange> exchanges, List<string> problems, CancellationToken cancellationToken)
    {
        var list = await SendAsync("GET", _management, "/__verify/faults", null, cancellationToken).ConfigureAwait(false);
        exchanges.Add(list);
        if (list.Status != 200 || ParseObject(list)?["faults"] is not JsonArray faults)
        {
            problems.Add($"faults の一覧が 200 の {{\"faults\": [...]}} で返らない（{list.Status}）");
            return;
        }

        var names = faults.OfType<JsonObject>().Select(f => Text(f, "name")).OfType<string>().ToList();
        var declaredNames = declaration["faults"] is JsonArray d ? d.Select(n => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null).OfType<string>().ToList() : [];
        if (!names.Order(StringComparer.Ordinal).SequenceEqual(declaredNames.Order(StringComparer.Ordinal), StringComparer.Ordinal))
        {
            problems.Add($"faults の一覧（{string.Join("、", names)}）と、宣言の faults（{string.Join("、", declaredNames)}）が違う");
        }

        if (faults.OfType<JsonObject>().Any(f => f["enabled"]?.GetValueKind() == JsonValueKind.True))
        {
            problems.Add("何もしていないのに、有効になっている異常がある");
        }

        if (names.Count == 0)
        {
            return;
        }

        var name = names[0];
        var enable = await SendAsync("POST", _management, "/__verify/faults", new JsonObject { ["name"] = name, ["enabled"] = true }.ToJsonString(), cancellationToken).ConfigureAwait(false);
        var disable = await SendAsync("POST", _management, "/__verify/faults", "{\"disable_all\":true}", cancellationToken).ConfigureAwait(false);
        exchanges.AddRange([enable, disable]);
        if (!Enabled(ParseObject(enable), name))
        {
            problems.Add($"異常 {name} を有効にしても、一覧で enabled にならない");
        }

        if (ParseObject(disable)?["faults"] is not JsonArray after || after.OfType<JsonObject>().Any(f => f["enabled"]?.GetValueKind() == JsonValueKind.True))
        {
            problems.Add("disable_all の後に、有効な異常が残る");
        }
    }

    private async Task<TestApiItem> MalformedAsync(JsonObject? declaration, CancellationToken cancellationToken)
    {
        const string title = "壊れた本文に 400、知らない /__verify/* に 404";
        if (declaration == null)
        {
            return new TestApiItem("T-4", title, "skipped", "能力の宣言が読めないので実行できず", []);
        }

        var exchanges = new List<TestApiExchange>
        {
            await SendAsync("POST", _management, "/__verify/settle", "{\"quiet_ms", cancellationToken).ConfigureAwait(false),
            await SendAsync("POST", _management, "/__verify/settle", "[1,2]", cancellationToken).ConfigureAwait(false),
            await SendAsync("POST", _management, "/__verify/settle", "{\"quiet_ms\":-1}", cancellationToken).ConfigureAwait(false),
            await SendAsync("GET", _management, "/__verify/no-such-endpoint-" + Guid.NewGuid().ToString("N")[..8], null, cancellationToken).ConfigureAwait(false),
        };
        var expected = new[] { 400, 400, 400, 404 };
        var problems = exchanges.Zip(expected).Where(p => p.First.Status != p.Second)
            .Select(p => $"{p.First.Method} {p.First.Url.AbsolutePath}（{p.First.RequestBody ?? "本文なし"}）が {p.First.Status}（{p.Second} のはず）").ToList();
        return new TestApiItem("T-4", title, problems.Count == 0 ? "passed" : "failed", problems.Count == 0 ? "4件とも期待どおり" : string.Join("。", problems), exchanges);
    }

    private async Task<TestApiItem> HiddenAsync(string id, string title, Uri baseUrl, CancellationToken cancellationToken)
    {
        // 存在しないパスの応答を基準にする（設計書 第17.3節 E-5：「存在しないパスと同じ応答」）
        var exchanges = new List<TestApiExchange>();
        var baseline = await SendAsync("GET", baseUrl, "/custos-no-such-path-" + Guid.NewGuid().ToString("N")[..8], null, cancellationToken).ConfigureAwait(false);
        exchanges.Add(baseline);
        if (baseline.Status == 0)
        {
            return new TestApiItem(id, title, "failed", $"つながらない：{baseline.Error}（{baseUrl}）", exchanges);
        }

        var problems = new List<string>();
        foreach (var (method, path) in Endpoints)
        {
            var exchange = await SendAsync(method, baseUrl, path, method == "POST" ? "{}" : null, cancellationToken).ConfigureAwait(false);
            exchanges.Add(exchange);
            var sameStatus = exchange.Status == baseline.Status || (exchange.Status == 405 && baseline.Status == 404);
            if (!sameStatus || exchange.ResponseBody.Contains("protocol_version", StringComparison.Ordinal) || exchange.ResponseBody.Contains("settled", StringComparison.Ordinal))
            {
                problems.Add($"{method} {path} が {exchange.Status}（存在しないパスは {baseline.Status}）");
            }
        }

        return new TestApiItem(id, title, problems.Count == 0 ? "passed" : "failed",
            problems.Count == 0 ? $"{Endpoints.Count} 件とも、存在しないパスと同じ {baseline.Status}（{baseUrl}）" : string.Join("。", problems), exchanges);
    }

    private async Task<TestApiExchange> SendAsync(string method, Uri baseUrl, string path, string? body, CancellationToken cancellationToken)
    {
        var url = new Uri(baseUrl, path);
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (body != null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (text.Length > 4096)
            {
                text = text[..4096] + "…（切り詰め）";
            }

            return new TestApiExchange(method, url, body, (int)response.StatusCode, text, Math.Round(watch.Elapsed.TotalMilliseconds, 1), null);
        }
        catch (HttpRequestException e)
        {
            return new TestApiExchange(method, url, body, 0, string.Empty, Math.Round(watch.Elapsed.TotalMilliseconds, 1), e.Message);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            return new TestApiExchange(method, url, body, 0, string.Empty, Math.Round(watch.Elapsed.TotalMilliseconds, 1), "時間切れ：" + e.Message);
        }
    }

    private static JsonObject? ParseObject(TestApiExchange? exchange)
    {
        if (exchange == null || exchange.ResponseBody.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(exchange.ResponseBody) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Declared(JsonObject declaration, string name) => declaration["capabilities"] is JsonObject c && c.ContainsKey(name);

    private static bool Enabled(JsonObject? body, string name) =>
        body?["faults"] is JsonArray faults && faults.OfType<JsonObject>().Any(f => Text(f, "name") == name && f["enabled"]?.GetValueKind() == JsonValueKind.True);

    private static string? Text(JsonObject? body, string key) =>
        body?[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static double? Number(JsonObject? body, string key) =>
        body?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? v.GetValue<double>() : null;

    private static string Format(double? value) => value is { } v ? v.ToString("0.#", CultureInfo.InvariantCulture) : "なし";
}
