using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Custos.Core.Conformance;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Util;
using Custos.Verification.Scenarios;
using Custos.Verification;

namespace Custos.Verification.Conformance;

/// <summary>C-1：UI から既知のデータを作り、状態の読み取り結果と一致すること（段階0の指示書 タスク8）。</summary>
public sealed class C1UiMatchesState : CoreItem
{
    /// <inheritdoc />
    public override ConformanceItemInfo Info { get; } = new("C-1", ConformanceCategory.C, ItemKind.Required, "共通", "画面で作ったデータと、状態の読み取り結果が一致", "第17.3節 C、段階0の指示書 タスク8");

    /// <inheritdoc />
    public override async Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var scenario = LoadScenario(context, "conformance/ui-create.yaml") ?? throw new CustosException("scenarios/conformance/ui-create.yaml がありません");
        var result = await RunScenarioAsync(context, scenario, "c1-ui-create", cancellationToken).ConfigureAwait(false);
        var evidence = new List<Evidence> { new("画面の操作と照合", "evidence/c1-ui-create.json") };
        evidence.AddRange(result.Steps.Where(s => s.Kind == "browser_screenshot" && s.Data?["path"] is not null).Select(s => new Evidence("スクリーンショット", Rel(context, s.Data?["path"]?.GetValue<string>() ?? string.Empty))));
        var checks = result.Steps.Count(s => s.Kind is "expect" or "assert");
        return result.Ok
            ? Pass($"画面から登録して部屋を作り、状態の読み取り結果と {checks} 項目が一致しました", evidence)
            : Fail($"一致しません：{result.Error}", evidence);
    }
}

/// <summary>C-2：スクリーンショットが真っ白でない、エラーページでない、連続して同じ画像でないこと。</summary>
public sealed class C2Screenshots : CoreItem
{
    /// <inheritdoc />
    public override ConformanceItemInfo Info { get; } = new("C-2", ConformanceCategory.C, ItemKind.Required, "共通", "スクリーンショットが有効（真っ白でない、エラーページでない、画面が変われば画像も変わる）", "第17.3節 C、第12.8節");

    /// <inheritdoc />
    public override async Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var platform = PlatformOf(context);
        var browser = await BrowserAsync(context, cancellationToken).ConfigureAwait(false);
        await browser.CallAsync("page.open", new JsonObject { ["page"] = "c2", ["url"] = Entry(context).ToString() }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        await browser.CallAsync("page.wait_for", new JsonObject { ["page"] = "c2", ["selector"] = "body", ["timeout_ms"] = 15000 }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var before = await ShotAsync(context, browser, "c2", "c2-before", cancellationToken).ConfigureAwait(false);

        // 画面を変える操作（検証用リポジトリの scenarios/conformance/screen-change.yaml。なければ画面を少し動かす）
        if (LoadScenario(context, "conformance/screen-change.yaml") is { } change)
        {
            var runner = new ScenarioRunner(platform, context.Run, _ => { });
            runner.Variables["page"] = JsonValue.Create("c2");
            var result = await runner.RunAsync(change, cancellationToken).ConfigureAwait(false);
            context.Run.WriteJson("evidence/c2-screen-change.json", result);
        }

        var after = await ShotAsync(context, browser, "c2", "c2-after", cancellationToken).ConfigureAwait(false);
        var text = await browser.CallObjectAsync("page.eval", new JsonObject { ["page"] = "c2", ["script"] = "() => ({ title: document.title, text: (document.body && document.body.innerText || '').slice(0, 2000) })" }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var pageText = text["result"]?["text"]?.GetValue<string>() ?? string.Empty;
        var title = text["result"]?["title"]?.GetValue<string>() ?? string.Empty;
        var errorPage = ErrorMarkers.Any(m => pageText.Contains(m, StringComparison.OrdinalIgnoreCase) || title.Contains(m, StringComparison.OrdinalIgnoreCase));
        var difference = Png.DifferenceRatio(before.Image, after.Image);
        var evidence = new List<Evidence> { new("画面が変わる前", Rel(context, before.Path)), new("画面が変わった後", Rel(context, after.Path)) };
        evidence.Add(new Evidence("判定", Rel(context, Write(context, "c2-screenshots", new JsonObject
        {
            ["before"] = Stats(before.Stats),
            ["after"] = Stats(after.Stats),
            ["difference_ratio"] = difference,
            ["title"] = title,
            ["error_page"] = errorPage,
        }))));
        await browser.CallAsync("page.close", new JsonObject { ["page"] = "c2" }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (before.Stats.LooksBlank || after.Stats.LooksBlank)
        {
            return Fail($"スクリーンショットが真っ白です（一色の割合 {N(Math.Max(before.Stats.DominantShare, after.Stats.DominantShare))}）", evidence);
        }

        if (errorPage)
        {
            return Fail($"エラーページが表示されています（{title}）", evidence);
        }

        return difference > 0.002
            ? Pass($"スクリーンショットは有効です（色 {before.Stats.DistinctColors} 種類、画面が変わる前後で {N(difference * 100)}% の画素が変化）", evidence)
            : Fail($"画面が変わったのに、画像がほとんど変わりません（{N(difference * 100)}%）", evidence);
    }

    private static readonly string[] ErrorMarkers = ["Application error", "Internal Server Error", "502 Bad Gateway", "This page could not be found", "404: This page"];

    private static JsonObject Stats(ImageStats stats) => new()
    {
        ["width"] = stats.Width,
        ["height"] = stats.Height,
        ["dominant_share"] = stats.DominantShare,
        ["distinct_colors"] = stats.DistinctColors,
        ["luminance_stddev"] = stats.LuminanceStdDev,
    };

    private static async Task<(string Path, RgbaImage Image, ImageStats Stats)> ShotAsync(ConformanceContext context, IAgentSession browser, string page, string name, CancellationToken cancellationToken)
    {
        var result = await browser.CallObjectAsync("page.screenshot", new JsonObject { ["page"] = page }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        var bytes = Convert.FromBase64String(result["png_b64"]?.GetValue<string>() ?? string.Empty);
        if (context.IsBroken(Breaks.BlankScreenshot))
        {
            // わざと壊す確認：スクリーンショットを真っ白な画像に差し替える
            var original = Png.Decode(bytes);
            bytes = Png.WhitePng(original.Width, original.Height);
        }

        var path = context.Run.WriteBytes($"screenshots/{name}.png", bytes);
        var image = Png.Decode(bytes);
        return (path, image, Png.Stats(image));
    }
}

/// <summary>C-3：わざと出したログ行が収集されていること。ブラウザのコンソールエラーも収集されていること。</summary>
public sealed class C3Logs : CoreItem
{
    /// <inheritdoc />
    public override ConformanceItemInfo Info { get; } = new("C-3", ConformanceCategory.C, ItemKind.Required, "共通", "わざと出したログ行と、ブラウザのコンソールエラーが集まる", "第17.3節 C、段階0の指示書 タスク8");

    /// <inheritdoc />
    public override async Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var foundation = PlatformOf(context).Foundation;

        // 目印には検証環境を示す語を入れない（アプリに見える場所に書くため）
        var marker = "trace-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var exec = await foundation.WriteAppOutputAsync(marker, toStandardError: false, cancellationToken).ConfigureAwait(false);
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        var logs = await foundation.AppLogsAsync(DateTimeOffset.UtcNow.AddMinutes(-2), cancellationToken).ConfigureAwait(false);
        var appCollected = logs.Contains(marker, StringComparison.Ordinal);

        var browser = await BrowserAsync(context, cancellationToken).ConfigureAwait(false);
        await browser.CallAsync("page.open", new JsonObject { ["page"] = "c3", ["url"] = Entry(context).ToString() }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        var browserMarker = "trace-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        await browser.CallAsync("page.eval", new JsonObject { ["page"] = "c3", ["script"] = $"() => {{ console.error('{browserMarker}'); return true; }}" }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        var console = await browser.CallObjectAsync("page.console", new JsonObject { ["page"] = "c3" }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var messages = console["messages"] as JsonArray ?? [];
        var browserCollected = messages.Any(m => m?["text"]?.GetValue<string>()?.Contains(browserMarker, StringComparison.Ordinal) == true && m?["level"]?.GetValue<string>() == "error");
        await browser.CallAsync("page.close", new JsonObject { ["page"] = "c3" }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var path = context.Run.WriteText("evidence/c3-app-log-tail.txt", logs.Length > 20000 ? logs[^20000..] : logs);
        var consolePath = Write(context, "c3-browser-console", console);
        var evidence = new List<Evidence> { new("アプリのログ（末尾）", Rel(context, path)), new("ブラウザのコンソール", Rel(context, consolePath)) };
        if (!exec.Succeeded)
        {
            return Fail("アプリのコンテナの標準出力に書き込めませんでした：" + exec.StandardError.Trim(), evidence);
        }

        return appCollected && browserCollected
            ? Pass("アプリの標準出力の目印の行と、ブラウザのコンソールエラーの両方が集まりました", evidence)
            : Fail($"集まっていません（アプリのログ：{appCollected}、ブラウザのコンソール：{browserCollected}）", evidence);
    }
}

/// <summary>
/// C-4：既知の通信が記録に残ること（段階0の指示書 タスク5）。ドライバの操作で送った要求と受け取った返事が、基盤の生の記録から作った事実に、
/// 過不足なく現れる（ドライバの操作の結果と、記録の突き合わせ）。接続の方式（ドライバが宣言した Transports。Socket.IO ならポーリング、WebSocket、切り替え）ごとに確かめる。
/// </summary>
public sealed class C4Records : CoreItem
{
    /// <inheritdoc />
    public override ConformanceItemInfo Info { get; } = new("C-4", ConformanceCategory.C, ItemKind.Required, "共通", "既知の通信が過不足なく記録に残る（ポーリング、WebSocket、切り替えの3通り）", "第17.3節 C、段階0の指示書 タスク5");

    /// <inheritdoc />
    public override async Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var platform = PlatformOf(context);
        var driver = platform.Driver;
        var runner = new ScenarioRunner(platform, context.Run, _ => { });
        var headers = await runner.BrowserLikeHeadersAsync(cancellationToken).ConfigureAwait(false);
        var headerValues = headers.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value is JsonValue v && v.TryGetValue<string>(out var text) ? text : p.Value?.ToJsonString() ?? string.Empty, StringComparer.Ordinal);

        // わざと壊す確認（bypass_proxy）：プロキシを通さないアプリの入口へつなぐ
        var url = context.IsBroken(Breaks.BypassProxy) ? platform.Foundation.DirectUrl : null;
        var probe = LoadProbeEvent(context);
        IReadOnlyList<string?> transports = driver.Declaration.Deployment.Transports is { Count: > 0 } declared ? [.. declared] : [null];
        var results = new JsonArray();
        var problems = new List<string>();
        foreach (var transport in transports)
        {
            var label = transport ?? "既定";
            var user = new DriverUser($"c4-{transport ?? "default"}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}");
            var startFact = ConformanceFacts.LastFactSeq(driver);
            var startRaw = platform.Foundation.TrafficSeq();
            OpenResult opened;
            try
            {
                opened = await driver.OpenAsync(user, new OpenOptions(Transport: transport, Headers: headerValues, Url: url, Timeout: TimeSpan.FromSeconds(15)), cancellationToken).ConfigureAwait(false);
                if (!opened.Connected)
                {
                    throw new CustosException(opened.Detail ?? "接続できない");
                }
            }
            catch (Exception e) when (e is CustosException or TimeoutException)
            {
                problems.Add($"{label}：接続できません（{e.Message}）");
                results.Add(new JsonObject { ["transport"] = label, ["error"] = e.Message });
                continue;
            }

            // 返事を求める要求を3回送る（ドライバが受け取った返事を控える）
            var replies = new List<JsonNode?>();
            var notSent = new List<string>();
            for (var i = 0; i < 3; i++)
            {
                var sent = await driver.SendAsync(user, new DriverInput(MessageChannel.Request, probe.Event, probe.Args.DeepClone()), cancellationToken).ConfigureAwait(false);
                if (sent.Status != SendStatus.Sent)
                {
                    notSent.Add(sent.Reason ?? sent.Status.ToString());
                }

                replies.Add(sent.Reply?.DeepClone());
            }

            // 接続の方式が途中で変わる（ポーリングから WebSocket へ）まで待ってから閉じる
            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            await driver.CloseAsync(user, true, cancellationToken).ConfigureAwait(false);
            await platform.SettleAsync(TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);

            // 基盤の生の記録から作った事実：この利用者の接続の送受信
            var facts = driver.Facts(startFact);
            var connections = facts.OfType<ConnectionFact>().Where(c => c.Event == ConnectionEvent.Opened && c.User == user.Name).ToList();
            var keys = connections.Select(c => c.Connection).ToHashSet(StringComparer.Ordinal);
            var mine = facts.Messages().Where(m => keys.Contains(m.Connection)).ToList();
            var recordedRequests = mine.Where(m => m.Direction == MessageDirection.ToApp && m.IsNamed() && m.Name == probe.Event).ToList();
            var recordedReplies = mine.Where(m => m.Direction == MessageDirection.FromApp && m.Channel == MessageChannel.Response).ToList();
            var argsMatch = recordedRequests.All(m => FactJson.Same(m.Payload, probe.Args));
            var repliesMatch = replies.Count == recordedReplies.Count
                && replies.Select(FactJson.Canonical).Order(StringComparer.Ordinal).SequenceEqual(recordedReplies.Select(r => FactJson.Canonical(r.Payload)).Order(StringComparer.Ordinal), StringComparer.Ordinal);
            var appIdMatches = opened.AppId == null || connections.Any(c => c.AppId == opened.AppId);
            var recordedTransports = mine.Select(m => m.Transport).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

            // 基盤の観測：この間に、記録用のプロキシを通った HTTP のやり取りがあり、事実の出どころがその範囲の生の記録であること
            var exchanges = platform.Foundation.HttpExchanges(startRaw, null).Count;
            var originsInRange = mine.All(m => m.Origin.Stream == RawStreams.Traffic && m.Origin.First > startRaw);
            results.Add(new JsonObject
            {
                ["transport"] = label,
                ["app_id"] = opened.AppId,
                ["connections"] = new JsonArray(keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
                ["sent"] = 3,
                ["not_sent"] = new JsonArray(notSent.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
                ["recorded_sent"] = recordedRequests.Count,
                ["replies_received"] = replies.Count,
                ["recorded_replies"] = recordedReplies.Count,
                ["reply_payloads_match"] = repliesMatch,
                ["args_match"] = argsMatch,
                ["app_id_matches"] = appIdMatches,
                ["http_exchanges"] = exchanges,
                ["origins_in_range"] = originsInRange,
                ["transports_recorded"] = new JsonArray(recordedTransports.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
            });
            if (keys.Count == 0 || exchanges == 0)
            {
                problems.Add($"{label}：この接続の記録がありません（プロキシを通っていない）");
                continue;
            }

            if (!originsInRange)
            {
                problems.Add($"{label}：事実の出どころが、この間の生の記録ではありません");
            }

            if (recordedRequests.Count != 3 || !argsMatch)
            {
                problems.Add($"{label}：送った要求 3 件のうち、記録にあるのは {recordedRequests.Count} 件");
            }

            if (!repliesMatch)
            {
                problems.Add($"{label}：受け取った返事と記録が一致しません（受信 {replies.Count}、記録 {recordedReplies.Count}）");
            }

            if (!appIdMatches)
            {
                problems.Add($"{label}：ドライバが返した接続の識別子（{opened.AppId}）が、記録の接続にありません");
            }
        }

        var path = Write(context, "c4-records", results);
        return problems.Count == 0
            ? Pass($"{transports.Count} 通りの接続の方式で、送った要求と受け取った返事が過不足なく記録にありました", [new Evidence("照合", Rel(context, path))])
            : Fail(string.Join("／", problems), [new Evidence("照合", Rel(context, path))]);
    }

    /// <summary>記録の確認に使う、副作用のないイベント（検証用リポジトリの scenarios/conformance/probe-event.yaml。なければ showRooms）。</summary>
    private static (string Event, JsonArray Args) LoadProbeEvent(ConformanceContext context)
    {
        var path = Path.Combine(context.Workspace.VerifyRepo, "scenarios", "conformance", "probe-event.yaml");
        if (File.Exists(path))
        {
            var scenario = Core.Scenarios.Scenario.Load(path);
            var step = scenario.Steps.FirstOrDefault(s => s.Kind == "emit");
            if (step != null)
            {
                return (step.Args["event"]?.GetValue<string>() ?? "showRooms", step.Args["args"] as JsonArray ?? []);
            }
        }

        return ("showRooms", [new JsonObject { ["maxPlayers"] = 4 }]);
    }
}
