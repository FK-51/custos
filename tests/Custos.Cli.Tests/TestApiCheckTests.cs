using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Verification.TestApi;

namespace Custos.Cli.Tests;

/// <summary>
/// custos testapi check の検査（T-1〜T-6）：契約どおりのテスト用API は合格し、よくある誤り（静かな時間を待たない settle、効かない種、
/// 本番用ビルドに残った口、知らない能力の宣言）は落ちる。
/// </summary>
public sealed class TestApiCheckTests
{
    private static readonly Uri Management = new("http://mgmt.test/");
    private static readonly Uri Public = new("http://public.test/");
    private static readonly Uri Production = new("http://prod.test/");

    [Fact]
    public async Task AGoodTestApiPasses()
    {
        var items = await RunAsync(new FakeApp());
        Assert.All(items, i => Assert.Equal("passed", i.Status));
        Assert.Equal("passed", TestApiChecker.Overall(items));
        Assert.Equal(["T-1", "T-2", "T-3", "T-4", "T-5", "T-6"], items.Select(i => i.Id));
    }

    [Fact]
    public async Task MissingUrlsMakeTheRunIncomplete()
    {
        using var http = new HttpClient(new FakeApp());
        var items = await new TestApiChecker(http, Management, null, null, _ => { }).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal("skipped", items.Single(i => i.Id == "T-5").Status);
        Assert.Equal("skipped", items.Single(i => i.Id == "T-6").Status);
        Assert.Equal("incomplete", TestApiChecker.Overall(items));
    }

    [Fact]
    public async Task ASettleThatDoesNotWaitFails()
    {
        var items = await RunAsync(new FakeApp { SettleWaits = false });
        var t2 = items.Single(i => i.Id == "T-2");
        Assert.Equal("failed", t2.Status);
        Assert.Contains("静かな時間", t2.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnIneffectiveSeedFails()
    {
        var items = await RunAsync(new FakeApp { SeedWorks = false });
        Assert.Equal("failed", items.Single(i => i.Id == "T-3").Status);
    }

    [Fact]
    public async Task ATestApiLeftInTheProductionBuildFails()
    {
        var items = await RunAsync(new FakeApp { ProductionHasTestApi = true });
        var t6 = items.Single(i => i.Id == "T-6");
        Assert.Equal("failed", t6.Status);
        Assert.Contains("/__verify/capabilities", t6.Detail, StringComparison.Ordinal);
        Assert.Equal("failed", TestApiChecker.Overall(items));
    }

    [Fact]
    public async Task UnknownCapabilitiesAndLenientParsingFail()
    {
        var items = await RunAsync(new FakeApp { ExtraCapability = "teleport", AcceptsBadBodies = true });
        Assert.Contains("teleport", items.Single(i => i.Id == "T-1").Detail, StringComparison.Ordinal);
        Assert.Equal("failed", items.Single(i => i.Id == "T-4").Status);
    }

    [Fact]
    public async Task AnUnreachableManagementPortFailsFirst()
    {
        var items = await RunAsync(new FakeApp { ManagementDown = true });
        Assert.Equal("failed", items[0].Status);
        Assert.Contains("つながらない", items[0].Detail, StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<TestApiItem>> RunAsync(FakeApp app)
    {
        using var http = new HttpClient(app);
        return await new TestApiChecker(http, Management, Public, Production, _ => { }).RunAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>題材：テスト用API を持つアプリ。管理用の口（mgmt.test）、テスト用ビルドの公開の口（public.test）、本番用ビルド（prod.test）。</summary>
    private sealed class FakeApp : HttpMessageHandler
    {
        private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);

        public bool SettleWaits { get; init; } = true;

        public bool SeedWorks { get; init; } = true;

        public bool ProductionHasTestApi { get; init; }

        public string? ExtraCapability { get; init; }

        public bool AcceptsBadBodies { get; init; }

        public bool ManagementDown { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri ?? throw new InvalidOperationException();
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var route = $"{request.Method.Method} {url.AbsolutePath}";
            if (url.Host == "mgmt.test")
            {
                if (ManagementDown)
                {
                    throw new HttpRequestException("Connection refused");
                }

                return await ManagementAsync(route, body, cancellationToken);
            }

            if (url.Host == "prod.test" && ProductionHasTestApi && route == "GET /__verify/capabilities")
            {
                return Json(200, Capabilities());
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") };
        }

        private async Task<HttpResponseMessage> ManagementAsync(string route, string body, CancellationToken cancellationToken)
        {
            JsonObject? parsed = null;
            if (route.StartsWith("POST", StringComparison.Ordinal))
            {
                try
                {
                    parsed = body.Length == 0 ? [] : JsonNode.Parse(body) as JsonObject;
                }
                catch (System.Text.Json.JsonException)
                {
                    parsed = null;
                }

                if (parsed == null && !AcceptsBadBodies)
                {
                    return Json(400, new JsonObject { ["error"] = "body must be a JSON object" });
                }
            }

            switch (route)
            {
                case "GET /__verify/capabilities":
                    return Json(200, Capabilities());
                case "POST /__verify/settle":
                    var quiet = parsed?["quiet_ms"]?.GetValue<int>() ?? 100;
                    if (quiet < 0 && !AcceptsBadBodies)
                    {
                        return Json(400, new JsonObject { ["error"] = "quiet_ms must be between 0 and 60000" });
                    }

                    if (SettleWaits)
                    {
                        await Task.Delay(Math.Max(quiet, 0), cancellationToken);
                    }

                    return Json(200, new JsonObject { ["settled"] = true, ["waited_ms"] = SettleWaits ? quiet : 0, ["quiet_for_ms"] = SettleWaits ? quiet : 0 });
                case "POST /__verify/seed":
                    var seed = parsed?["seed"];
                    var result = new JsonObject { ["installed"] = seed != null, ["seed"] = seed?.DeepClone() };
                    if (seed != null && parsed?["sample"]?.GetValue<int>() is int count)
                    {
                        var random = SeedWorks ? new Random(seed.GetValue<int>()) : Random.Shared;
                        result["samples"] = new JsonArray(Enumerable.Range(0, count).Select(_ => (JsonNode?)random.Next(1000000)).ToArray());
                    }

                    return Json(200, result);
                case "POST /__verify/reset":
                    return Json(200, new JsonObject { ["ok"] = true, ["hooks"] = new JsonArray() });
                case "GET /__verify/faults":
                    return Json(200, Faults());
                case "POST /__verify/faults":
                    if (parsed?["name"]?.GetValue<string>() is { } name)
                    {
                        _enabled.Add(name);
                    }

                    if (parsed?["disable_all"]?.GetValue<bool>() == true)
                    {
                        _enabled.Clear();
                    }

                    return Json(200, Faults());
                default:
                    return Json(404, new JsonObject { ["error"] = "not found" });
            }
        }

        private JsonObject Capabilities()
        {
            var capabilities = new JsonObject { ["settle"] = "1.0", ["seed"] = "1.0", ["reset"] = "1.0", ["faults"] = "1.0" };
            if (ExtraCapability != null)
            {
                capabilities[ExtraCapability] = "1.0";
            }

            return new JsonObject
            {
                ["protocol_version"] = "0.1",
                ["role"] = "server",
                ["implementation"] = "fake-testapi",
                ["capabilities"] = capabilities,
                ["faults"] = new JsonArray("slow-response"),
            };
        }

        private JsonObject Faults() => new()
        {
            ["faults"] = new JsonArray(new JsonObject { ["name"] = "slow-response", ["enabled"] = _enabled.Contains("slow-response") }),
        };

        private static HttpResponseMessage Json(int status, JsonObject body) =>
            new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
