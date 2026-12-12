using System.Text.Json.Nodes;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Util;
using Custos.Verification.Kit;

namespace Custos.Web.SocketIO.Tests;

/// <summary>適合キットの、Docker を使わない部分（真実の記録との突き合わせ、本番との一致の正規化、題材の読み込み）。</summary>
public sealed class KitTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException(json);

    private static TruthEvent Truth(long seq, string kind, string json) => new(seq, 0, kind, Obj(json));

    private static MessageFact WithUser(MessageFact fact, string? user, string? correlation = null) => fact with { User = user, Correlation = correlation ?? fact.Correlation };

    /// <summary>alice（アプリの識別子 c1）が registPlayer を要求し、返事と yourTurn を受け取る。</summary>
    private static (List<TruthEvent> Truth, List<Fact> Facts) Sample()
    {
        var truth = new List<TruthEvent>
        {
            Truth(1, "connect", """{"conn":"c1"}"""),
            Truth(2, "recv", """{"conn":"c1","name":"registPlayer","payload":[{"name":"a"}],"request":true}"""),
            Truth(3, "reply", """{"conn":"c1","name":"registPlayer","payload":[{"playerId":"p1"}]}"""),
            Truth(4, "send", """{"conn":"c1","name":"yourTurn","payload":[{"choices":[1,2]}]}"""),
        };
        var facts = new List<Fact>
        {
            TestFacts.Opened(1, "k1", "c1", "alice"),
            WithUser(TestFacts.Message(2, "2026-01-01T00:00:00Z", "k1", MessageDirection.ToApp, MessageChannel.Request, "registPlayer", """[{"name":"a"}]"""), "alice", "1"),
            WithUser(TestFacts.Message(3, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Response, null, """[{"playerId":"p1"}]"""), "alice", "1"),
            WithUser(TestFacts.Message(4, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "yourTurn", """[{"choices":[1,2]}]"""), "alice"),
        };
        return (truth, facts);
    }

    [Fact]
    public void ObservationMatchesWhenFactsAgreeWithTruth()
    {
        var (truth, facts) = Sample();
        var (problems, details) = KitRunner.CompareObservation(truth, facts, 0);
        Assert.Empty(problems);
        Assert.Equal(3, details["truth_events"]?.GetValue<int>());
        Assert.Equal(3, details["facts_matched"]?.GetValue<int>());
    }

    [Fact]
    public void ObservationReportsAMissedMessage()
    {
        var (truth, facts) = Sample();
        facts.RemoveAt(3);
        var (problems, _) = KitRunner.CompareObservation(truth, facts, 0);
        Assert.Contains(problems, p => p.Contains("送った yourTurn", StringComparison.Ordinal) && p.Contains("事実がない", StringComparison.Ordinal));
    }

    [Fact]
    public void ObservationReportsAFactThatIsNotInTheTruth()
    {
        var (truth, facts) = Sample();
        facts.Add(WithUser(TestFacts.Message(5, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "ghost", "[1]"), "alice"));
        var (problems, _) = KitRunner.CompareObservation(truth, facts, 0);
        Assert.Contains(problems, p => p.Contains("真実の記録にない事実", StringComparison.Ordinal) && p.Contains("ghost", StringComparison.Ordinal));
    }

    [Fact]
    public void ObservationReportsAChangedPayload()
    {
        var (truth, facts) = Sample();
        facts[3] = WithUser(TestFacts.Message(4, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "yourTurn", """[{"choices":[2,1]}]"""), "alice");
        var (problems, _) = KitRunner.CompareObservation(truth, facts, 0);
        Assert.Contains(problems, p => p.Contains("事実がない", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("真実の記録にない事実", StringComparison.Ordinal));
    }

    [Fact]
    public void ObservationReportsTheWrongRecipientAndTheWrongUser()
    {
        var (truth, facts) = Sample();
        truth.Add(Truth(5, "connect", """{"conn":"c2"}"""));
        truth.Add(Truth(6, "send", """{"conn":"c2","name":"anotherTurn","payload":[{}]}"""));
        facts.Add(TestFacts.Opened(5, "k2", "c2", "bob"));
        // アプリは c2（bob）に送ったのに、ドライバは c1 の接続で報告した
        facts.Add(WithUser(TestFacts.Message(6, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "anotherTurn", "[{}]"), "alice"));
        var (problems, _) = KitRunner.CompareObservation(truth, facts, 0);
        Assert.Contains(problems, p => p.Contains("別の宛先", StringComparison.Ordinal));

        var (truth2, facts2) = Sample();
        facts2[3] = WithUser((MessageFact)facts2[3], "bob");
        var (problems2, _) = KitRunner.CompareObservation(truth2, facts2, 0);
        Assert.Contains(problems2, p => p.Contains("利用者の取り違え", StringComparison.Ordinal));
    }

    [Fact]
    public void ObservationReportsAReplyPairedWithTheWrongRequest()
    {
        var (truth, facts) = Sample();
        facts[2] = WithUser((MessageFact)facts[2], "alice", "99");
        var (problems, _) = KitRunner.CompareObservation(truth, facts, 0);
        Assert.Contains(problems, p => p.Contains("registPlayer への返事", StringComparison.Ordinal));
    }

    [Fact]
    public void ParityNormalizationMasksDeclaredPathsAndNumbersConnections()
    {
        var events = new List<TruthEvent>
        {
            Truth(1, "connect", """{"conn":"zzz"}"""),
            Truth(2, "connect", """{"conn":"aaa"}"""),
            Truth(3, "send", """{"conn":"aaa","name":"yourTurn","payload":[{"roomId":"room-1","x":1}]}"""),
            Truth(4, "recv", """{"conn":"zzz","name":"ready","payload":[{"roomId":"room-1"}]}"""),
            Truth(5, "state", """{"hash":"abc"}"""),
        };
        var lines = KitRunner.Normalize(events, ["$.roomId"]);
        Assert.Equal(["#1 recv ready [{\"roomId\":\"<masked>\"}]", "#2 send yourTurn [{\"roomId\":\"<masked>\",\"x\":1}]"], lines);

        // 中身に入った接続の識別子は、出てきた順の番号にする（本番用ビルドとテスト用ビルドで違う乱数のため）
        var echoed = new List<TruthEvent>
        {
            Truth(1, "connect", """{"conn":"Qrcnt5W4"}"""),
            Truth(2, "reply", """{"conn":"Qrcnt5W4","name":"hello","payload":[null,{"seat":"Qrcnt5W4","list":["Qrcnt5W4","x"]}]}"""),
        };
        Assert.Equal(["#1 reply hello [null,{\"list\":[\"<conn#1>\",\"x\"],\"seat\":\"<conn#1>\"}]"], KitRunner.Normalize(echoed, []));
    }

    [Fact]
    public void LogLinesAreComparedWithoutTheContainerTimestamp()
    {
        Assert.Equal("card game listening on 3000", KitRunner.LogLine("2026-12-12T10:25:00.692996973Z card game listening on 3000"));
        Assert.Equal("card game listening on 3000", KitRunner.LogLine("card game listening on 3000\r"));
        Assert.Equal("12 apples", KitRunner.LogLine("12 apples"));
    }

    [Fact]
    public void LeftoverConnectionsCountOnlyConnectsAfterTheAppRestarted()
    {
        // 以前の利用者の切断 → 題材の起動し直し → 以前の利用者がつなぎ直す（ドライバのリセットの中で起きる変異 M9）
        var events = new List<TruthEvent>
        {
            Truth(10, "disconnect", """{"conn":"old"}"""),
            Truth(11, "start", """{"pid":2}"""),
            Truth(12, "state", """{"hash":"h"}"""),
            Truth(13, "connect", """{"conn":"again"}"""),
            Truth(14, "recv", """{"conn":"again","name":"ready","payload":[{}]}"""),
        };
        Assert.Equal(1, KitRunner.LeftoverConnections(events));
        Assert.Equal(0, KitRunner.LeftoverConnections(events.Take(3).ToList()));
        // 起動し直す前の接続（リセットの前に残っていたもの）は数えない
        Assert.Equal(0, KitRunner.LeftoverConnections([Truth(9, "connect", """{"conn":"x"}"""), Truth(11, "start", """{"pid":2}""")]));
    }

    [Fact]
    public void TruthLogSkipsHalfWrittenLinesAndReadsAfterTheGivenNumber()
    {
        var dir = Directory.CreateTempSubdirectory("custos-kit-");
        try
        {
            var path = Path.Combine(dir.FullName, "truth.jsonl");
            File.WriteAllText(path, "{\"seq\":1,\"t\":1,\"kind\":\"start\"}\n{\"seq\":2,\"t\":2,\"kind\":\"connect\",\"conn\":\"c1\"}\n{\"seq\":3,\"t\":3,\"ki");
            Assert.Equal(2, TruthLog.Read(path).Count);
            Assert.Equal("c1", Assert.Single(TruthLog.Read(path, 1)).Conn);
            Assert.Equal(2, TruthLog.LastSeq(path));
            Assert.Empty(TruthLog.Read(Path.Combine(dir.FullName, "none.jsonl")));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void TheVisibleSubjectDeclaresItsHolesWithoutMarkersInTheCode()
    {
        var root = Path.Combine(Workspace.FindFrameworkRepo(), "kit", "visible");
        var subject = Assert.Single(KitSubject.Discover(root, "web-socketio", hidden: false));
        Assert.Equal("cardgame", subject.Name);
        Assert.Equal(3998, subject.ControlPort);
        Assert.Equal(["kit-game.yaml"], subject.Observe);
        Assert.Equal(["H1", "H2", "H3", "H4", "H5", "H6"], subject.Holes.Select(h => h.Id));
        Assert.All(subject.Holes, h => Assert.True(File.Exists(Path.Combine(subject.Dir, "holes", h.Id + ".patch")), h.Id));

        // 題材のコードに、穴の目印のコメントを書かない（作業指示書 タスク6の6）
        foreach (var file in Directory.EnumerateFiles(subject.AppDir, "*", SearchOption.AllDirectories).Where(f => !f.Contains("node_modules", StringComparison.Ordinal) && (f.EndsWith(".js", StringComparison.Ordinal) || f.EndsWith(".html", StringComparison.Ordinal))))
        {
            var text = File.ReadAllText(file);
            foreach (var marker in new[] { "H1", "H2", "H3", "H4", "H5", "H6", "穴", "hole", "BUG", "REF-" })
            {
                Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void HolesThatNeedUndeclaredCapabilitiesAreExcluded()
    {
        var root = Path.Combine(Workspace.FindFrameworkRepo(), "kit", "visible");
        var subject = Assert.Single(KitSubject.Discover(root, "web-socketio", hidden: false));
        var declaration = new DriverDeclaration("test", "0", DriverDeclaration.CurrentProtocolVersion,
            [new DriverCapability(DriverCapabilities.FactsMessage, 1), new DriverCapability(DriverCapabilities.FactsConnection, 1), new DriverCapability(DriverCapabilities.OpsBot, 1)],
            new DriverDeployment(null, null, null, [], []));
        var (covered, excluded) = KitRunner.SplitHoles(subject, declaration);
        Assert.Equal(["H2", "H3", "H4", "H5"], covered.Select(h => h.Id));
        Assert.Equal(["H1", "H6"], excluded.Select(h => h.Id));
    }

    [Fact]
    public void ReceivedValuesCompareNumbersAsDoubles()
    {
        Assert.True(KitRunner.SameAsReceived(JsonNode.Parse("[9007199254740992,1e+21]"), JsonNode.Parse("[9007199254740993,1e21]")));
        Assert.True(KitRunner.SameAsReceived(JsonNode.Parse("[0,1.5,-1]"), new JsonArray(JsonValue.Create(0), JsonValue.Create(1.5), JsonValue.Create(-1))));
        Assert.False(KitRunner.SameAsReceived(JsonNode.Parse("[1]"), JsonNode.Parse("[\"1\"]")));
        Assert.False(KitRunner.SameAsReceived(JsonNode.Parse("{\"a\":1}"), JsonNode.Parse("{\"a\":1,\"b\":null}")));
        Assert.True(KitRunner.SameAsReceived(JsonNode.Parse("{\"b\":[null],\"a\":\"x\"}"), JsonNode.Parse("{\"a\":\"x\",\"b\":[null]}")));
    }

    [Fact]
    public void DeeplyNestedPayloadsStayOutOfTheFactButKeepTheirHash()
    {
        var deep = JsonNode.Parse(new string('[', 2000) + new string(']', 2000), documentOptions: new System.Text.Json.JsonDocumentOptions { MaxDepth = 4096 });
        var (payload, size, sha) = FactJson.Payload(new JsonArray(deep));
        Assert.Null(payload);
        Assert.Equal(4002, size);
        Assert.Equal(FactJson.Sha256(new JsonArray(JsonNode.Parse(new string('[', 2000) + new string(']', 2000), documentOptions: new System.Text.Json.JsonDocumentOptions { MaxDepth = 4096 }))), sha);
        Assert.NotNull(FactJson.Payload(JsonNode.Parse("[[[1]]]")).Payload);
    }

    [Fact]
    public void TheInputBatteryCoversTheKindsTheInstructionsName()
    {
        var labels = KitRunner.InputBattery().Select(i => i.Label).ToList();
        foreach (var required in new[] { "null", "long_string", "control_chars", "fraction", "booleans", "no_args" })
        {
            Assert.Contains(required, labels);
        }

        Assert.Equal(labels.Count, labels.Distinct(StringComparer.Ordinal).Count());
    }
}

/// <summary>適合キットの変異（ドライバを包むもの）が、事実の突き合わせで見つかる形に事実を変えること。</summary>
public sealed class KitMutantTests
{
    /// <summary>事実を返すだけのドライバ（ほかの口は使わない）。</summary>
    public class FactsOnlyProxy : System.Reflection.DispatchProxy
    {
        internal IReadOnlyList<Fact> Items { get; set; } = [];

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IDriver.Facts) && args is [long since]
                ? Items.Where(f => f.Seq > since).ToList()
                : throw new NotSupportedException(targetMethod?.Name);
    }

    private static IDriver FactsOnlyDriver(IReadOnlyList<Fact> facts)
    {
        var driver = System.Reflection.DispatchProxy.Create<IDriver, FactsOnlyProxy>();
        ((FactsOnlyProxy)(object)driver).Items = facts;
        return driver;
    }

    private static JsonObject Obj(string json) => JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException(json);

    private static (List<TruthEvent> Truth, List<Fact> Facts) Sample()
    {
        var truth = new List<TruthEvent>
        {
            new(1, 0, "connect", Obj("""{"conn":"c1"}""")),
            new(2, 0, "connect", Obj("""{"conn":"c2"}""")),
            new(3, 0, "recv", Obj("""{"conn":"c1","name":"hello","payload":["alice"],"request":true}""")),
            new(4, 0, "reply", Obj("""{"conn":"c1","name":"hello","payload":[null,{"seat":"s1","token":"abcdef"}]}""")),
            new(5, 0, "send", Obj("""{"conn":"c1","name":"turn","payload":[{"budget":37,"choices":[0,10,20]}]}""")),
            new(6, 0, "send", Obj("""{"conn":"c2","name":"turn","payload":[{"budget":55,"choices":[0,10]}]}""")),
        };
        static MessageFact M(long seq, string connection, string user, MessageDirection direction, MessageChannel channel, string? name, string payload, string? correlation = null) =>
            TestFacts.Message(seq, "2026-01-01T00:00:00Z", connection, direction, channel, name, payload) with { User = user, Correlation = correlation };
        var facts = new List<Fact>
        {
            TestFacts.Opened(1, "k1", "c1", "alice"),
            TestFacts.Opened(2, "k2", "c2", "bob"),
            M(3, "k1", "alice", MessageDirection.ToApp, MessageChannel.Request, "hello", """["alice"]""", "7"),
            M(4, "k1", "alice", MessageDirection.FromApp, MessageChannel.Response, null, """[null,{"seat":"s1","token":"abcdef"}]""", "7"),
            M(5, "k1", "alice", MessageDirection.FromApp, MessageChannel.Event, "turn", """[{"budget":37,"choices":[0,10,20]}]"""),
            M(6, "k2", "bob", MessageDirection.FromApp, MessageChannel.Event, "turn", """[{"budget":55,"choices":[0,10]}]"""),
        };
        return (truth, facts);
    }

    private static KitMutant Mutant(string kind, string parameters = "{}") => new("T", "test", kind, Obj(parameters), ["observation"], false);

    [Fact]
    public void TheUnmutatedSampleMatches()
    {
        var (truth, facts) = Sample();
        Assert.Empty(KitRunner.CompareObservation(truth, facts, 0).Problems);
    }

    [Theory]
    [InlineData("drop_messages", """{"name":"turn","every":2}""")]
    [InlineData("drop_messages", """{"mode":"first_per_connection","direction":"from_app"}""")]
    [InlineData("alter_payload", """{"mode":"round_numbers"}""")]
    [InlineData("alter_payload", """{"mode":"reverse_arrays"}""")]
    [InlineData("alter_payload", """{"mode":"drop_key"}""")]
    [InlineData("alter_payload", """{"mode":"trim_strings"}""")]
    [InlineData("fabricate_messages", "{}")]
    [InlineData("swap_connections", "{}")]
    [InlineData("shift_correlation", "{}")]
    [InlineData("mislabel_user", "{}")]
    public void FactMutantsAreFoundByTheObservationCheck(string kind, string parameters)
    {
        var (truth, facts) = Sample();
        var mutated = KitMutants.Wrap(FactsOnlyDriver(facts), Mutant(kind, parameters)).Facts(0);
        Assert.NotEmpty(KitRunner.CompareObservation(truth, mutated, 0).Problems);
    }

    [Fact]
    public void TheVisibleMutantListCoversAppendixA()
    {
        var root = Workspace.FindFrameworkRepo();
        var mutants = KitMutants.Load(Path.Combine(root, "kit", "mutants", "visible", "web-socketio.yaml"), hidden: false);
        Assert.Equal(Enumerable.Range(1, 17).Select(i => "M" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)), mutants.Select(m => m.Id));
        Assert.All(mutants, m => Assert.NotEmpty(m.Checks));
        Assert.All(mutants, m => Assert.All(m.Checks, c => Assert.Contains(c, KitOptions.CheckNames)));
        var m17 = mutants.Single(m => m.Id == "M17");
        Assert.True(File.Exists(m17.InAppPartPatch), m17.InAppPartPatch);
        Assert.True(mutants.Single(m => m.Id == "M16").InAppPartInProduction);
    }

    [Theory]
    [InlineData("alter_payload", """{"mode":"reverse_arrays","direction":"to_app"}""")]
    [InlineData("drop_close", "{}")]
    public void TheObservationInputsAndCloseExposeMutantsTheScenariosMiss(string kind, string parameters)
    {
        var (truth, facts) = Sample();
        truth.Add(new TruthEvent(10, 0, "connect", Obj("""{"conn":"c3"}""")));
        facts.Add(TestFacts.Opened(10, "k3", "c3", "kit-observe"));
        var seq = 11L;
        foreach (var input in KitRunner.ObservationInputs())
        {
            truth.Add(new TruthEvent(seq, 0, "recv", new JsonObject { ["conn"] = "c3", ["name"] = "kitEcho", ["payload"] = input.DeepClone(), ["request"] = false }));
            facts.Add(TestFacts.Message(seq, "2026-01-01T00:00:00Z", "k3", MessageDirection.ToApp, MessageChannel.Event, "kitEcho", input.ToJsonString()) with { User = "kit-observe" });
            seq++;
        }

        truth.Add(new TruthEvent(seq, 0, "disconnect", Obj("""{"conn":"c3","reason":"client namespace disconnect"}""")));
        facts.Add(new ConnectionFact { Seq = seq, At = DateTimeOffset.UnixEpoch, Origin = new FactOrigin(RawStreams.Traffic, seq, seq), Connection = "k3", Event = ConnectionEvent.Closed, User = "kit-observe" });
        Assert.Empty(KitRunner.CompareObservation(truth, facts, 0).Problems);
        var mutated = KitMutants.Wrap(FactsOnlyDriver(facts), Mutant(kind, parameters)).Facts(0);
        Assert.NotEmpty(KitRunner.CompareObservation(truth, mutated, 0).Problems);
    }

    [Fact]
    public void EveryMutantReadFromYamlCanBeApplied()
    {
        var root = Workspace.FindFrameworkRepo();
        var mutants = KitMutants.Load(Path.Combine(root, "kit", "mutants", "visible", "web-socketio.yaml"), hidden: false).ToList();
        var dir = Directory.CreateTempSubdirectory("custos-mutants-");
        try
        {
            // 隠しの変異と同じ書き方（数の設定は YAML から long で届く）
            var extra = Path.Combine(dir.FullName, "web-socketio.yaml");
            File.WriteAllText(extra, "version: 1\nmutants:\n  - { id: X1, kind: lag_facts, parameters: { lag_ms: 3000 }, checks: [observation] }\n  - { id: X2, kind: fake_send, parameters: { every: 3 }, checks: [operation] }\n  - { id: X3, kind: drop_messages, parameters: { every: 2, name: turn }, checks: [observation] }\n");
            mutants.AddRange(KitMutants.Load(extra, hidden: true));
            var (_, facts) = Sample();
            foreach (var mutant in mutants)
            {
                var driver = KitMutants.Wrap(FactsOnlyDriver(facts), mutant);
                if (mutant.Kind is "drop_messages" or "alter_payload" or "fabricate_messages" or "swap_connections" or "shift_correlation" or "drop_unreadable" or "mislabel_user" or "lag_facts" or "drop_close")
                {
                    Assert.NotNull(driver.Facts(0));
                }
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void StateCheckFindsStaleAndMissingValues()
    {
        var expected = new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["c1"] = JsonValue.Create(37), ["c2"] = JsonValue.Create(55) };
        Assert.Empty(KitRunner.CompareState("view.budget", expected, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["c1"] = JsonValue.Create(37), ["c2"] = JsonValue.Create(55) }));
        Assert.Contains(KitRunner.CompareState("view.budget", expected, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["c1"] = JsonValue.Create(100), ["c2"] = JsonValue.Create(55) }), p => p.Contains("値が違う", StringComparison.Ordinal));
        Assert.Contains(KitRunner.CompareState("view.budget", expected, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["c1"] = JsonValue.Create(37) }), p => p.Contains("読めない", StringComparison.Ordinal));
        var (truth, _) = Sample();
        var derived = KitRunner.ExpectedState(truth, ["turn"], "$.budget");
        Assert.Equal(37, derived["c1"]?.GetValue<int>());
        Assert.Equal(55, derived["c2"]?.GetValue<int>());
    }
}

/// <summary>アダプタの常時の自己検査（custos adapter coverage）の数え方。</summary>
public sealed class AdapterCoverageTests
{
    [Fact]
    public void CountsCoveredRecordsBytesUnreadableAndEventsAfterSettle()
    {
        var t0 = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var index = new List<TrafficRecordInfo>
        {
            new(1, t0, "ws_message", 100),
            new(2, t0, "ws_message", 300),
            new(3, t0, "http_request", 600),
            new(4, t0.AddMilliseconds(200), "ws_message", 50),
        };
        var facts = new List<Fact>
        {
            TestFacts.Message(1, "2026-01-01T00:00:00Z", "k1", MessageDirection.ToApp, MessageChannel.Event, "a", "[1]"),
            TestFacts.Message(2, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "b", "[2]"),
            new UnreadableFact { Seq = 3, At = t0, Origin = new FactOrigin(RawStreams.Traffic, 3, 3), Reason = "知らない種類のパケット：9" },
            TestFacts.Message(4, "2026-01-01T00:00:00.200Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "late", "[3]"),
        };
        var settles = new List<SettleNote> { new(t0.AddMilliseconds(100), 2, true) };
        var result = AdapterCoverage.Compute(index, facts, settles);
        Assert.Equal(3, result["records_covered"]?.GetValue<long>());
        Assert.Equal(0.75, result["records_ratio"]?.GetValue<double>());
        Assert.Equal(450, result["bytes_covered"]?.GetValue<long>());
        Assert.Equal("知らない種類のパケット", (result["unreadable"] as JsonArray)?[0]?["kind"]?.ToString());
        Assert.Equal(1, result["events_after_settle"]?.GetValue<int>());
        Assert.Contains("http_request（読めなかった）", (result["uncovered_kinds"] as JsonArray ?? []).Select(k => k?["kind"]?.ToString()));
    }

    [Fact]
    public void ContentFreeRecordsStaticAssetsAndReactionsToTheNextActionDoNotCount()
    {
        var t0 = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var index = new List<TrafficRecordInfo>
        {
            new(1, t0, "http_request", 0, "GET"),
            new(2, t0, "http_response", 50000, "GET", "application/javascript"),
            new(3, t0, "ws_message", 10),
            new(4, t0.AddMilliseconds(150), "ws_message", 10),
            new(5, t0.AddMilliseconds(160), "ws_message", 10),
        };
        var facts = new List<Fact>
        {
            TestFacts.Message(3, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "a", "[1]"),
            TestFacts.Message(4, "2026-01-01T00:00:00.150Z", "k1", MessageDirection.ToApp, MessageChannel.Request, "next", "[2]"),
            TestFacts.Message(5, "2026-01-01T00:00:00.160Z", "k1", MessageDirection.FromApp, MessageChannel.Response, null, "[3]"),
        };
        var result = AdapterCoverage.Compute(index, facts, [new SettleNote(t0.AddMilliseconds(100), 3, true)]);
        Assert.Equal(3, result["records"]?.GetValue<int>());
        Assert.Equal(1.0, result["records_ratio"]?.GetValue<double>());
        Assert.Equal(1, result["records_without_content"]?.GetValue<int>());
        Assert.Equal(50000, result["static_assets"]?["bytes"]?.GetValue<long>());
        Assert.Equal(0, result["events_after_settle"]?.GetValue<int>());
    }

    [Fact]
    public void InvalidMessagesFromTheAppCountAsUnreadableAndBytesAreSplitByDirection()
    {
        var t0 = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var index = new List<TrafficRecordInfo>
        {
            new(1, t0, "http_request", 40000, "POST", null, ToApp: true),
            new(2, t0, "ws_message", 100),
            new(3, t0, "ws_message", 30),
        };
        var facts = new List<Fact>
        {
            TestFacts.Message(2, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, "a", "[1]"),
            TestFacts.Message(3, "2026-01-01T00:00:00Z", "k1", MessageDirection.FromApp, MessageChannel.Event, null, "[2]") with { Valid = false, Error = "unknown packet type 9" },
        };
        var result = AdapterCoverage.Compute(index, facts, []);
        Assert.Equal(1.0, result["from_app_bytes_ratio"]?.GetValue<double>());
        Assert.True(result["bytes_ratio"]?.GetValue<double>() < 0.01);
        Assert.Equal("決まりに合わない：unknown packet type 9", (result["unreadable"] as JsonArray)?[0]?["kind"]?.ToString());
    }

    [Fact]
    public void FindingsNameEachKindOfAdapterScopeProblem()
    {
        var coverage = new JsonObject
        {
            ["below_threshold"] = new JsonArray("割合が低い"),
            ["unreadable"] = new JsonArray(new JsonObject { ["kind"] = "x", ["count"] = 2 }),
            ["unreadable_state_keys"] = new JsonArray("view.k"),
            ["events_after_settle"] = 3,
        };
        var findings = AdapterCoverage.Findings(coverage).Select(f => f?.ToString() ?? string.Empty).ToList();
        Assert.Equal(4, findings.Count);
        Assert.Contains(findings, f => f.Contains("view.k", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Contains("3 回", StringComparison.Ordinal));
    }
}

/// <summary>適合キットの作成役（割り当ての制約と、作業場所に置くもの）。</summary>
public sealed class KitRoleTests
{
    [Fact]
    public void TheFrameworkAssignsDifferentModelsToTheTwoAuthors()
    {
        var config = KitRoles.Load(Workspace.FindFrameworkRepo());
        var adapter = Custos.Core.Agents.AgentSelection.Configured(config, KitRoles.AdapterAuthor);
        var kit = Custos.Core.Agents.AgentSelection.Configured(config, KitRoles.KitAuthor);
        Assert.NotEqual(adapter.Label, kit.Label);
        Assert.Empty(KitRoles.Problems(config));
    }

    [Fact]
    public void SameAgentAndModelForBothAuthorsIsAnError()
    {
        var config = new Custos.Core.Config.AgentsConfig(
            "claude-code",
            null,
            new Dictionary<string, Custos.Core.Config.RoleAssignment>(StringComparer.Ordinal)
            {
                [KitRoles.AdapterAuthor] = new(KitRoles.AdapterAuthor, "claude-code", "m"),
                [KitRoles.KitAuthor] = new(KitRoles.KitAuthor, "claude-code", "m"),
            },
            [[KitRoles.AdapterAuthor, KitRoles.KitAuthor]],
            "warn",
            0);
        Assert.Contains(KitRoles.Problems(config), p => p.Contains("differ に反しています", StringComparison.Ordinal));
        var withoutConstraint = config with { Differ = [] };
        Assert.Contains(KitRoles.Problems(withoutConstraint), p => p.Contains("constraints", StringComparison.Ordinal));
    }

    [Fact]
    public void TheAdapterAuthorWorkspaceHoldsOnlyWhatTheRoleMaySee()
    {
        var framework = Workspace.FindFrameworkRepo();
        var dir = Directory.CreateTempSubdirectory("custos-author-");
        try
        {
            var record = Path.Combine(dir.FullName, "verify-visible.json");
            File.WriteAllText(record, """{"set":"visible","driver":"web-socketio"}""");
            var target = Path.Combine(dir.FullName, "ws");
            AuthoringWorkspace.PrepareAdapterAuthor(framework, "web-socketio", target, fromScratch: true, [record]);
            Assert.True(File.Exists(Path.Combine(target, "spec", "driver-contract.md")));
            Assert.True(File.Exists(Path.Combine(target, "contract", "Drivers", "Driver.cs")));
            Assert.True(File.Exists(Path.Combine(target, "visible", "web-socketio", "cardgame", "kit.yaml")));
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(target, "driver")));
            Assert.False(Directory.Exists(Path.Combine(target, "mutants")));
            Assert.DoesNotContain(Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories), f => Path.GetFileName(f) is "CLAUDE.md" or "AGENTS.md" or "GEMINI.md");

            var hidden = Path.Combine(dir.FullName, "verify-all.json");
            File.WriteAllText(hidden, """{"set":"all","driver":"web-socketio"}""");
            Assert.Throws<CustosException>(() => AuthoringWorkspace.PrepareAdapterAuthor(framework, "web-socketio", target, fromScratch: true, [hidden]));

            var kit = Path.Combine(dir.FullName, "kit");
            AuthoringWorkspace.PrepareKitAuthor(framework, "web-socketio", kit);
            Assert.False(Directory.Exists(Path.Combine(kit, "driver")));
            Assert.DoesNotContain(Directory.EnumerateFiles(kit, "*.cs", SearchOption.AllDirectories), _ => true);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
