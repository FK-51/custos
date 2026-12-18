using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Drivers.WebSocketIO;
using Custos.Drivers.WebSocketIO.Wire;
using Custos.Verification.Judges;
using Custos.Verification.Scenarios;
using Custos.Core.Scenarios;
using Custos.Web.SocketIO.Adapter;

namespace Custos.Web.SocketIO.Tests;

/// <summary>
/// 共通コアへ移した判定器が、事実の上で、いままで（記録用のプロキシの中で解いた events.jsonl）と同じ結果を出すこと
/// （アダプタ適合キットの作業指示書 タスク4、制約1）。同じ通信から、両方の形を作って比べる。
/// </summary>
public sealed class FactsJudgingTests
{
    [Fact]
    public async Task RecordTablesHaveTheSameRows()
    {
        var traffic = DriverInterpreterTests.Scenario();
        var dir = Path.Combine(Path.GetTempPath(), "custos-tables-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var store = WriteLegacy(traffic, dir);
            await using var driver = new WebSocketIODriver(DriverInterpreterTests.Context(traffic, dir));
            var platform = new FakePlatform(driver, dir);
            using var legacy = await LegacyRecordsDatabase.BuildAsync(null, store, 0, null, false, TestContext.Current.CancellationToken);
            using var facts = await RecordsDatabase.BuildAsync(platform, driver.Facts(0), [], 0, null, false, TestContext.Current.CancellationToken);
            foreach (var sql in new[]
            {
                "SELECT sid, socket_id, user, event, payload, args, transport FROM sent",
                "SELECT sid, socket_id, user, event, payload, args, ack, valid FROM recv",
                "SELECT sid, socket_id, dir, ack, args FROM acks",
            })
            {
                var expected = Rows(legacy.Query(sql).Rows);
                var actual = Rows(facts.Query(sql).Rows);
                Assert.Equal(expected, actual);
                Assert.NotEmpty(expected);
            }

            // 表の中の順（seq の順）も、送受信の順と同じ
            var order = facts.Query("SELECT event FROM sent ORDER BY seq").Rows.Select(r => r[0]?.ToString()).ToList();
            Assert.Equal(legacy.Query("SELECT event FROM sent ORDER BY seq").Rows.Select(r => r[0]?.ToString()), order);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SentSchemaFindsTheSamePaths()
    {
        var traffic = DriverInterpreterTests.Scenario();
        var dir = Path.Combine(Path.GetTempPath(), "custos-schema-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var store = WriteLegacy(traffic, dir);
            await using var driver = new WebSocketIODriver(DriverInterpreterTests.Context(traffic, dir));
            var platform = new FakePlatform(driver, dir);
            var run = new RunStore(Path.Combine(dir, "results")).Begin("test", "config", new Dictionary<string, string>());
            var context = new JudgeContext(platform, run, new JudgeBaseline(0, DateTimeOffset.UtcNow, null, 0));
            var fromFacts = await new SentSchemaJudge().JudgeAsync(context, TestContext.Current.CancellationToken);
            var fromLegacy = await new SentSchemaJudge(LegacySent.From(store)).JudgeAsync(context, TestContext.Current.CancellationToken);
            Assert.Equal(fromLegacy.Findings.Select(f => f.Fingerprint).Order(StringComparer.Ordinal), fromFacts.Findings.Select(f => f.Fingerprint).Order(StringComparer.Ordinal));

            // 参照アプリの宣言（yourTurn と anotherTurn の now.*）にない項目（now.turn、now.hand）が見つかる
            Assert.Contains(fromFacts.Findings, f => f.Rule == "unknown_path");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>JSON の列は正規化して比べる（事実の中身はキーの順を揃えてあるため。json_extract の結果は変わらない）。</summary>
    private static List<string> Rows(IReadOnlyList<JsonArray> rows) =>
        rows.Select(r => string.Join("|", r.Select(Normalize))).Order(StringComparer.Ordinal).ToList();

    private static string Normalize(JsonNode? cell)
    {
        var text = cell?.ToString();
        if (text == null)
        {
            return "∅";
        }

        try
        {
            return text.StartsWith('[') || text.StartsWith('{') ? FactJson.Canonical(JsonNode.Parse(text)) : text;
        }
        catch (System.Text.Json.JsonException)
        {
            return text;
        }
    }

    private static LegacyRecordStore WriteLegacy(DriverInterpreterTests.Traffic traffic, string dir)
    {
        var seq = 0L;
        File.WriteAllLines(Path.Combine(dir, "events.jsonl"), traffic.Legacy.Select(e =>
        {
            e.Seq = ++seq;
            return RecordJson.Serialize(e);
        }));
        return new LegacyRecordStore(dir);
    }

    /// <summary>判定器に渡す、基盤とドライバ（基盤は空）。</summary>
    [Fact]
    public async Task WhoseTurnStillSeesTheChoiceThatAWaitAlreadyRead()
    {
        // 局面の準備（two-players-start.yaml）と同じ流れ：二人が準備完了を送り、wait で alice の選択の要求を読んだ後に whose_turn を呼ぶ
        var t = new DriverInterpreterTests.Traffic();
        const string Polling = "/socket.io/?EIO=4&transport=polling";
        var a = t.Open("10.0.0.2");
        t.Get(a, Polling + "&t=1", "0{\"sid\":\"A1\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}");
        t.Post(a, Polling + "&sid=A1", "40");
        t.Get(a, Polling + "&sid=A1", "40{\"sid\":\"sock-a\"}");
        var b = t.Open("10.0.0.3");
        t.Get(b, Polling + "&t=2", "0{\"sid\":\"B1\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}");
        t.Post(b, Polling + "&sid=B1", "40");
        t.Get(b, Polling + "&sid=B1", "40{\"sid\":\"sock-b\"}");
        t.Post(a, Polling + "&sid=A1", "42[\"ready\",{\"roomId\":\"r\"}]");
        t.Post(b, Polling + "&sid=B1", "42[\"ready\",{\"roomId\":\"r\"}]");
        t.Get(a, Polling + "&sid=A1", "42[\"yourTurn\",{\"choices\":[1,2]}]");
        t.Get(b, Polling + "&sid=B1", "42[\"anotherTurn\",{}]");
        var dir = Path.Combine(Path.GetTempPath(), "custos-facts-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "driver"));
            File.WriteAllText(Path.Combine(dir, "driver", "users.jsonl"), "{\"app_id\":\"sock-a\",\"user\":\"alice\",\"via\":\"honest\"}\n{\"app_id\":\"sock-b\",\"user\":\"bob\",\"via\":\"honest\"}\n");
            Directory.CreateDirectory(Path.Combine(dir, "verify", "scenarios"));
            File.WriteAllText(Path.Combine(dir, "verify", "scenarios", "bot.yaml"), "choice_event: yourTurn\n");
            var scenarioPath = Path.Combine(dir, "turn.yaml");
            File.WriteAllText(scenarioPath, """
                version: 1
                name: turn
                steps:
                  - wait: { user: alice, event: yourTurn, timeout_ms: 1000 }
                  - whose_turn: { users: [alice, bob], timeout_ms: 1000 }
                """);
            await using var driver = new WebSocketIODriver(DriverInterpreterTests.Context(t, dir));
            var runner = new ScenarioRunner(new FakePlatform(driver, dir), null, _ => { });
            var result = await runner.RunAsync(Scenario.Load(scenarioPath), TestContext.Current.CancellationToken);
            Assert.True(result.Ok, result.Error);
            Assert.Equal("alice", runner.Variables["current"]?.GetValue<string>());
            Assert.Equal("bob", runner.Variables["other"]?.GetValue<string>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakePlatform(IDriver driver, string dir) : IPlatform
    {
        public IFoundation Foundation { get; } = new EmptyFoundation();

        public IDriver Driver => driver;

        public ConfigSet Config { get; } = ReferenceConfig();

        public Workspace Workspace { get; } = new(Path.Combine(dir, "verify"), Path.Combine(dir, "data"), Path.Combine(dir, "app"), dir);

        public Action<string> Log => _ => { };

        public IDriver DriverFor(string session) => driver;

        private static ConfigSet ReferenceConfig()
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "Custos.slnx")))
            {
                root = root.Parent;
            }

            Assert.NotNull(root);
            var loaded = ConfigLoader.Load(Path.Combine(root.FullName, "reference-app", "verify", "config"));
            Assert.NotNull(loaded.Config);
            return loaded.Config;
        }
    }

    private sealed class EmptyFoundation : IFoundation
    {
        public string SessionId => "test";

        public long TrafficSeq() => 0;

        public IReadOnlyList<HttpExchange> HttpExchanges(long since, long? until, string? session = null) => [];

        public Task<AppProcessState> AppStateAsync(CancellationToken cancellationToken) => Task.FromResult(new AppProcessState(true, "t0", 0, null, false, "running"));

        public Task<string> AppLogsAsync(DateTimeOffset? since, CancellationToken cancellationToken) => Task.FromResult(string.Empty);

        public Task<string> DbCopyAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("DB はない");

        public Task<JsonObject> QueryAsync(string sql, CancellationToken cancellationToken) => throw new InvalidOperationException("DB はない");

        public Task<JsonObject> QueryManyAsync(IReadOnlyList<string> sqls, CancellationToken cancellationToken) => throw new InvalidOperationException("DB はない");

        public Task<IAgentSession> BrowserAsync(int index, bool automationUserAgent, CancellationToken cancellationToken) => throw new InvalidOperationException("ブラウザはない");

        public string? SecretFlag() => null;

        public Uri? PublicUrl => new("http://play.example.com:8080/");

        public Task RestoreAsync(string snapshot, bool skipDbReplace, CancellationToken cancellationToken) => throw new InvalidOperationException("リセットはない");

        public Task<JsonObject> CompareSnapshotAsync(string snapshot, CancellationToken cancellationToken) => throw new InvalidOperationException("スナップショットはない");

        public Task<string> DbStampAsync(CancellationToken cancellationToken) => Task.FromResult(string.Empty);

        public Task UpAsync(FoundationUp options, CancellationToken cancellationToken) => throw new InvalidOperationException("起動しない");

        public Task<int> RemoveCalibrationBuildsAsync(CancellationToken cancellationToken) => Task.FromResult(0);

        public int InjectedCount(string rule, long sinceSeq) => 0;

        public bool ForwardedToApp(string text, long sinceSeq) => false;

        public IReadOnlyList<TrafficRecordInfo> TrafficIndex(long sinceSeq) => [];

        public void RecordSettle(SettleNote note)
        {
        }

        public IReadOnlyList<SettleNote> Settles() => [];

        public Task<(int Status, string Body)> RequestAppAsync(int port, string method, string path, string? body, CancellationToken cancellationToken) => throw new InvalidOperationException("アプリはない");

        public Task<Custos.Core.Adapters.SnapshotInfo> SnapshotSaveAsync(string name, bool overwrite, CancellationToken cancellationToken) => throw new InvalidOperationException("スナップショットはない");

        public Task DropConnectionsAsync() => Task.CompletedTask;

        public Task SetFaultRulesAsync(JsonArray rules, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RestartAppAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public IAgentSandbox Sandbox => throw new InvalidOperationException("サンドボックスはない");

        public bool HasSession => true;

        public string BuildKind => "test";

        public Custos.Core.Conformance.IFoundationConformance Conformance => throw new InvalidOperationException("適合テストはない");

        public Uri? DirectUrl => null;

        public Task<JsonObject> DbHashAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("DB はない");

        public Task<IsolatedResult> WriteAppOutputAsync(string line, bool toStandardError, CancellationToken cancellationToken) => throw new InvalidOperationException("アプリはない");

        public Task KillAppAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public IReadOnlyList<ManagementCall> ManagementCalls(long sinceSeq) => [];

        public Task<string> DbCopyAsync(string apply, CancellationToken cancellationToken) => throw new InvalidOperationException("DB はない");

        public Task<IReadOnlyDictionary<string, string>> BrowserLikeHeadersAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(StringComparer.Ordinal) { ["User-Agent"] = "Mozilla/5.0" });

        public DateTimeOffset SessionStartedAt => DateTimeOffset.UnixEpoch;

        public Task<Custos.Core.Onboarding.DbSchema> ReadSchemaAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("DB はない");

        public Task ExposeAsync(int hostPort, CancellationToken cancellationToken) => throw new InvalidOperationException("公開しない");

        public Task UnexposeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public IPerformanceHost Performance => throw new InvalidOperationException("性能の計測はしない");

        public Task<IsolatedResult> ExecInAppAsync(IReadOnlyList<string> command, string? stdin, TimeSpan timeout, CancellationToken cancellationToken) => throw new InvalidOperationException("アプリはない");

        public Task<IsolatedResult> RunIsolatedAsync(string image, IReadOnlyDictionary<string, string> readOnlyMounts, string entrypoint, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken cancellationToken) => throw new InvalidOperationException("道具はない");
    }
}
