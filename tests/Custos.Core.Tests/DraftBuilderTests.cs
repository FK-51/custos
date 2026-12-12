using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Onboarding;

namespace Custos.Core.Tests;

/// <summary>
/// 下書き（設計書 第24.10節、作業指示書 タスク6）、宣言なしで回る検査（第24.11節、タスク7）、取り込みと承認（第24.13節、タスク8）。
/// 参照アプリに似た、合成した二人分の記録を使う（相手の手札を送ってしまう不具合入り）。
/// </summary>
public sealed class DraftBuilderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-draft-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _t0 = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private long _seq;

    public DraftBuilderTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "config"));
        foreach (var file in Directory.GetFiles(Path.Combine(ConfigDefaultsTests.RepositoryRoot(), "reference-app", "verify", "config")))
        {
            File.Copy(file, Path.Combine(_dir, "config", Path.GetFileName(file)));
        }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ObservedMessage M(string dir, string kind, string? name, string party, string payload, int ms = 0) =>
        new(++_seq, dir, kind, name, party, (JsonArray)(JsonNode.Parse(payload) ?? new JsonArray()), _t0.AddMilliseconds(_seq * 1000 + ms));

    /// <summary>二人が登録し、部屋を作って入り、3回の手番で選ぶ。送る状態に相手の手札が入っている。</summary>
    private List<ObservedMessage> Session()
    {
        var list = new List<ObservedMessage>
        {
            M("c2s", "event", "registPlayer", "A", """[{"name":"alice"}]"""),
            M("s2c", "ack", "registPlayer", "A", """[{"playerId":"player-alice-1","reconnectToken":"rt-0000000001"}]"""),
            M("c2s", "event", "createRoom", "A", """[{"roomName":"r1"}]"""),
            M("s2c", "ack", "createRoom", "A", """[{"roomId":"room-7f3a9c2e"}]"""),
            M("c2s", "event", "joinRoom", "A", """["room-7f3a9c2e"]"""),
            M("c2s", "event", "registPlayer", "B", """[{"name":"bob"}]"""),
            M("s2c", "ack", "registPlayer", "B", """[{"playerId":"player-bob-22","reconnectToken":"rt-0000000002"}]"""),
            M("s2c", "event", "roomList", "B", """[{"rooms":[{"id":"room-7f3a9c2e","name":"r1"}]}]"""),
            M("c2s", "event", "joinRoom", "B", """["room-7f3a9c2e"]"""),
            M("c2s", "event", "ready", "A", """[{"roomId":"room-7f3a9c2e"}]"""),
            M("c2s", "event", "ready", "B", """[{"roomId":"room-7f3a9c2e"}]"""),
        };
        int[][] hands = [[1, 2, 3], [4, 5, 6], [2, 3, 7], [5, 6, 8], [3, 7, 9], [6, 8, 10]];
        for (var turn = 0; turn < 3; turn++)
        {
            var mine = string.Join(",", hands[turn * 2]);
            var theirs = string.Join(",", hands[(turn * 2) + 1]);
            var yourTurn = M("s2c", "event", "yourTurn", "A", $$$"""[{"now":{"myHands":[{{{mine}}}],"opponentHand":[{{{theirs}}}],"turn":{{{turn}}}},"choices":[{{{mine}}}],"kind":"play"}]""");
            list.Add(yourTurn);
            list.Add(yourTurn with { Seq = ++_seq, Event = "anotherTurn", Party = "B", Payload = (JsonArray)(JsonNode.Parse($$$"""[{"now":{"myHands":[{{{theirs}}}],"opponentHand":[{{{mine}}}],"turn":{{{turn}}}}}]""") ?? new JsonArray()), At = yourTurn.At.AddMilliseconds(5) });
            list.Add(M("c2s", "event", "playerChoice", "A", $$$"""[{"roomId":"room-7f3a9c2e","choice":{{{hands[turn * 2][1]}}}}]"""));
        }

        list.Add(M("s2c", "event", "redirectToResult", "A", """[{"url":"/result/1"}]"""));
        list.Add(M("s2c", "event", "redirectToResult", "B", """[{"url":"/result/1"}]""", 3));
        return list;
    }

    private static DbSchema Schema() => new(
    [
        new DbTable("Player", [new DbColumn("id", "TEXT", true, 1), new DbColumn("name", "TEXT", true, 0), new DbColumn("reconnectToken", "TEXT", false, 0)], []),
        new DbTable("GameLogAction", [new DbColumn("id", "INTEGER", true, 1), new DbColumn("gameSessionId", "TEXT", true, 0), new DbColumn("sequenceNumber", "INTEGER", true, 0)], []),
    ]);

    private ConfigSet EmptyConfig()
    {
        foreach (var file in new[] { "state.yaml", "authority.yaml", "invariants.yaml", "security.yaml" })
        {
            File.Delete(Path.Combine(_dir, "config", file));
        }

        return ConfigLoader.Load(Path.Combine(_dir, "config")).Require();
    }

    [Fact]
    public void ComparisonsFindTheOpponentHandCrossing()
    {
        var messages = Session();
        var comparisons = MessageAnalysis.ComparePaths(messages);
        Assert.Contains(comparisons, c => c.Path == "$.now.myHands" && c.Differs);
        Assert.Contains(comparisons, c => c.Path == "$.now.turn" && c.Same && !c.Differs);
        var crossing = Assert.Single(MessageAnalysis.Crossings(messages), c => c.From == "$.now.myHands");
        Assert.Equal("$.now.opponentHand", crossing.To);

        // 小さい値（手番の数）は交差に数えない
        Assert.DoesNotContain(MessageAnalysis.Crossings(messages), c => c.From == "$.now.turn");
    }

    [Fact]
    public void CredentialCandidatesByNameAndSchema()
    {
        var credentials = MessageAnalysis.Credentials(Session(), Schema());
        Assert.Contains(credentials, c => c.Name == "registPlayer（ack） $.reconnectToken" && c.Strength == "name");
        Assert.Contains(credentials, c => c.Name == "Player.reconnectToken" && c.Source == "column");
        Assert.DoesNotContain(credentials, c => c.Name.Contains("gameSessionId", StringComparison.Ordinal));
        Assert.True(MessageAnalysis.CredentialLikeName("sessionToken"));
        Assert.False(MessageAnalysis.CredentialLikeName("authorName"));
    }

    [Fact]
    public void TheDraftCoversTheFactLayer()
    {
        var config = EmptyConfig();
        var output = DraftBuilder.Build(new DraftInput(Session(), Schema(), config, ["obs-1"], [], [new ColumnStats("Player", "reconnectToken", 20, 0)], [new SequenceStats("GameLogAction", "sequenceNumber", "gameSessionId", 10, 1)]));
        var items = output.Index.Items;

        // 状態キー（DB と、送られた状態）
        Assert.Contains(items, i => i.File == "state.yaml" && i.Path == "state.player.reconnect_token" && i.Direction == DraftDirection.Tighten);
        var hands = Assert.Single(items, i => i.File == "state.yaml" && i.Value.Contains("$.now.myHands", StringComparison.Ordinal));

        // 交差した路は「人間が決める」。同じ値の路は「全員」（緩める）
        var decide = Assert.Single(items, i => i.Path == $"{hands.Path}.visibility");
        Assert.Equal(DraftStatus.Decide, decide.Status);
        Assert.Contains("$.now.opponentHand", decide.Summary, StringComparison.Ordinal);
        Assert.Contains(items, i => i.Path.EndsWith("now_turn.visibility", StringComparison.Ordinal) && i.Value == "all" && i.Direction == DraftDirection.Loosen);

        // ack で渡された秘密の値は本人だけ、列は秘密の値の候補
        Assert.Contains(items, i => i.Path == "state.player.reconnect_token.visibility" && i.Value == "owner" && i.Direction == DraftDirection.Neutral);
        var secret = Assert.Single(items, i => i.File == "security.yaml");
        Assert.Equal("player.reconnect_token", secret.Value);
        Assert.NotEmpty(secret.Requires);

        // 入力と、送ってよい路（相手の手札の路も、観測どおりに緩める下書きとして出る。交差の組と分かる説明つき）
        Assert.Contains(items, i => i.Path == "inputs.event playerChoice" && i.Value == "{ accepts: [choice, roomId] }");
        Assert.Contains(items, i => i.Path == "inputs.event joinRoom" && i.Value == "{ accepts: [] }");
        var opponent = Assert.Single(items, i => i.Path == "sent.yourTurn.paths[]" && i.Value == "$.now.opponentHand");
        Assert.Contains("交差の組", opponent.Summary, StringComparison.Ordinal);

        // 構造の不変条件（連番は、欠けが少ない組だけ）
        Assert.Contains(items, i => i.File == "invariants.yaml" && i.Value.Contains("contiguous_game_log_action_sequence_number", StringComparison.Ordinal));

        // 局面は人間が決める
        Assert.Contains(items, i => i.Path == "phases" && i.Status == DraftStatus.Decide);

        // 証拠は seq で、秘密の値そのものは下書きに写さない
        Assert.All(items, i => Assert.DoesNotContain("rt-0000000001", i.Value + i.Summary, StringComparison.Ordinal));
        Assert.DoesNotContain(output.Files, f => f.Content.Contains("rt-000000000", StringComparison.Ordinal));
    }

    [Fact]
    public void ScenarioDraftsReferToEarlierReplies()
    {
        var output = DraftBuilder.Build(new DraftInput(Session(), Schema(), EmptyConfig(), ["obs-1"], [], [], []));
        var start = Assert.Single(output.Files, f => f.Path == "drafts/scenarios/two-players-start.yaml").Content;
        Assert.Contains("emit: { user: \"alice\", event: createRoom, args: [{ roomName: \"alice-{run}\" }], save: { room: \"$[0].roomId\" } }", start, StringComparison.Ordinal);
        Assert.Contains("emit: { user: \"bob\", event: joinRoom, args: [\"{room}\"] }", start, StringComparison.Ordinal);
        Assert.Contains("remember: { user: \"bob\", key: room, value: \"{room}\" }", start, StringComparison.Ordinal);
        Assert.Contains("name: \"alice-{run}\"", start, StringComparison.Ordinal);
        Assert.DoesNotContain("room-7f3a9c2e", start, StringComparison.Ordinal);

        var bot = Assert.Single(output.Files, f => f.Path == "drafts/scenarios/bot.yaml").Content;

        Assert.Contains("choice_event: yourTurn", bot, StringComparison.Ordinal);
        Assert.Contains("choices_path: \"$.choices\"", bot, StringComparison.Ordinal);
        Assert.Contains("reply_event: playerChoice", bot, StringComparison.Ordinal);
        Assert.Contains("reply_template: { roomId: \"{room}\", choice: \"{choice}\" }", bot, StringComparison.Ordinal);
        Assert.Contains("end_events: [redirectToResult]", bot, StringComparison.Ordinal);
        Assert.Contains("room_key: room", bot, StringComparison.Ordinal);

        var register = Assert.Single(output.Files, f => f.Path == "drafts/scenarios/security/register.yaml").Content;
        Assert.Contains("event: registPlayer, args: [{ name: \"{name}\" }], ack: true", register, StringComparison.Ordinal);
        Assert.Contains(output.Files, f => f.Path == "drafts/scenarios/bot-game.yaml" && f.Content.Contains("bot: { users: [\"a{game}\", \"b{game}\"]", StringComparison.Ordinal));
        Assert.Contains(output.Files, f => f.Path == "drafts/scenarios/fuzz/templates.yaml" && f.Content.Contains("event: playerChoice", StringComparison.Ordinal));
    }

    [Fact]
    public void UndeclaredCrossingIsPendingAndDeclaredCrossingIsABug()
    {
        var messages = Session();
        var empty = EmptyConfig();
        var credentials = MessageAnalysis.Credentials(messages, null);
        var pending = UndeclaredChecks.Run(messages, empty, credentials);
        var crossing = Assert.Single(pending, f => f.Rule == "value_crossing" && f.Summary.Contains("$.now.myHands の値", StringComparison.Ordinal));
        Assert.True(crossing.IsPendingDeclaration);
        Assert.Equal("visibility yourTurn $.now.myHands", crossing.PendingDeclaration);

        // 名前だけの資格情報の候補（連番）は、宣言待ちの「予測できる秘密」
        Assert.All(pending.Where(f => f.Rule == "predictable_secret"), f => Assert.True(f.IsPendingDeclaration));
        Assert.Contains(pending, f => f.Rule == "predictable_secret");

        // 部屋の ID（二人とも受け取った値）は資格情報ではない。越境は宣言待ち
        Assert.All(pending.Where(f => f.Rule == "secret_crossing"), f => Assert.True(f.IsPendingDeclaration));

        // 手札を本人だけと宣言すると、交差は不具合になる
        File.WriteAllText(Path.Combine(_dir, "config", "state.yaml"), "version: 1\nstate:\n  sent.now_my_hands: { type: list, per: player, source: { socket: { events: [yourTurn, anotherTurn], path: \"$.now.myHands\" } } }\n");
        File.WriteAllText(Path.Combine(_dir, "config", "authority.yaml"), "version: 1\nactors: [owner]\nstate:\n  sent.now_my_hands: { visibility: owner }\n");
        var declared = ConfigLoader.Load(Path.Combine(_dir, "config")).Require();
        var bug = Assert.Single(UndeclaredChecks.Run(messages, declared, credentials), f => f.Rule == "value_crossing" && f.Summary.Contains("$.now.myHands の値", StringComparison.Ordinal));
        Assert.False(bug.IsPendingDeclaration);

        // 「全員」と宣言した路は指摘しない
        File.WriteAllText(Path.Combine(_dir, "config", "authority.yaml"), "version: 1\nactors: [owner]\nstate:\n  sent.now_my_hands: { visibility: all }\n");
        var everyone = ConfigLoader.Load(Path.Combine(_dir, "config")).Require();
        Assert.DoesNotContain(UndeclaredChecks.Run(messages, everyone, credentials), f => f.Rule == "value_crossing" && f.Summary.Contains("$.now.myHands の値", StringComparison.Ordinal));
    }

    [Fact]
    public void SecretCrossingOfARoomIdIsPending()
    {
        // 部屋の ID（推測しにくいが全員に見せる値）が、作った人の後に別の人へ送られた：可視性の宣言がない間は宣言待ち
        var messages = new List<ObservedMessage>
        {
            M("s2c", "ack", "createRoom", "A", """[{"roomId":"Zq83kLm2Pq91xYt7"}]"""),
            M("s2c", "event", "roomList", "B", """[{"rooms":[{"id":"Zq83kLm2Pq91xYt7"}]}]"""),
        };
        var findings = UndeclaredChecks.Run(messages, EmptyConfig(), []);
        var crossing = Assert.Single(findings, f => f.Rule == "secret_crossing");
        Assert.True(crossing.IsPendingDeclaration);
    }

    [Fact]
    public void AcceptAppendsKeepingCommentsAndChecksTheMeaning()
    {
        var authority = Path.Combine(_dir, "config", "authority.yaml");
        File.WriteAllText(authority, "# 人間が書いたコメント\n" + File.ReadAllText(authority));
        var config = ConfigLoader.Load(Path.Combine(_dir, "config")).Require();
        var output = DraftBuilder.Build(new DraftInput(Session(), Schema(), config, ["obs-1"], [], [], []));
        var stateKey = Assert.Single(output.Index.Items, i => i.File == "state.yaml" && i.Value.Contains("$.now.turn", StringComparison.Ordinal));
        var visibility = output.Index.Items.Single(i => i.Path == $"{stateKey.Path}.visibility");
        var sent = output.Index.Items.Single(i => i.Path == "sent.yourTurn.paths[]" && i.Value == "$.now.opponentHand");
        Assert.DoesNotContain(output.Index.Items, i => i.Path.StartsWith("inputs.", StringComparison.Ordinal));
        var touched = DraftApplier.Apply(_dir, [stateKey, visibility, sent], null);
        Assert.Contains(Path.Combine("config", "authority.yaml"), touched);
        var text = File.ReadAllText(authority);
        Assert.StartsWith("# 人間が書いたコメント", text, StringComparison.Ordinal);
        Assert.Contains("\"$.now.opponentHand\"", text, StringComparison.Ordinal);
        var after = ConfigLoader.Load(Path.Combine(_dir, "config")).Require();
        Assert.Contains("$.now.opponentHand", after.Authority.Sent["yourTurn"].Paths);
        Assert.Equal(Visibility.All, after.Authority.Resolve(stateKey.Path["state.".Length..]).Visibility);

        // 人間が決める項目は取り込めない（何も書かない）
        var decide = output.Index.Items.First(i => i.Status == DraftStatus.Decide);
        var before = File.ReadAllText(authority);
        Assert.Throws<Util.CustosException>(() => DraftApplier.Apply(_dir, [decide], null));
        Assert.Equal(before, File.ReadAllText(authority));
    }

    [Fact]
    public void AcceptCreatesMissingFilesAndRollsBackOnMismatch()
    {
        var config = EmptyConfig();
        var output = DraftBuilder.Build(new DraftInput(Session(), Schema(), config, ["obs-1"], [], [new ColumnStats("Player", "reconnectToken", 20, 0)], []));
        var secret = output.Index.Items.Single(i => i.File == "security.yaml");
        var key = output.Index.Items.Single(i => secret.Requires.Contains(i.Id));
        var invariant = output.Index.Items.First(i => i.File == "invariants.yaml");
        DraftApplier.Apply(_dir, [key, secret, invariant], null);
        var after = ConfigLoader.Load(Path.Combine(_dir, "config")).Require();
        Assert.Equal(["player.reconnect_token"], after.Security?.SecretStateKeys);
        Assert.Single(after.Invariants?.Invariants ?? []);

        // 状態キーなしで秘密の値だけを取り込むと、参照の誤りになり、元に戻す
        File.Delete(Path.Combine(_dir, "config", "security.yaml"));
        var other = secret with { Value = "player.unknown", Requires = [] };
        Assert.Throws<Util.CustosException>(() => DraftApplier.Apply(_dir, [other], null));
        Assert.False(File.Exists(Path.Combine(_dir, "config", "security.yaml")));
    }

    [Fact]
    public void DirectionsFollowAppendixC()
    {
        static DraftDirection D(string fact, string? old, string? @new) =>
            ConfigFacts.Diff(old == null ? new Dictionary<string, string>() : new Dictionary<string, string> { [fact] = old }, @new == null ? new Dictionary<string, string>() : new Dictionary<string, string> { [fact] = @new }).Single().Direction;
        Assert.Equal(DraftDirection.Tighten, D("state:k", null, "int player sql"));
        Assert.Equal(DraftDirection.Loosen, D("state:k", "int player sql", null));
        Assert.Equal(DraftDirection.Neutral, D("visibility:k", null, "owner"));
        Assert.Equal(DraftDirection.Tighten, D("visibility:k", null, "none"));
        Assert.Equal(DraftDirection.Loosen, D("visibility:k", null, "members"));
        Assert.Equal(DraftDirection.Loosen, D("visibility:k", "members", "all"));
        Assert.Equal(DraftDirection.Tighten, D("visibility:k", "all", "owner"));
        Assert.Equal(DraftDirection.Loosen, D("input:event x", "a", "a,b"));
        Assert.Equal(DraftDirection.Loosen, D("sent:e $.p", null, "allowed"));
        Assert.Equal(DraftDirection.Loosen, D("phase:play current_player", "a", "a,b"));
        Assert.Equal(DraftDirection.Tighten, D("invariant:i", null, "sql high 1 q"));
        Assert.Equal(DraftDirection.Loosen, D("invariant:i", "sql high 1 q", null));
        Assert.Equal(DraftDirection.Loosen, D("invariant:i", "sql high 1 q", "sql high 1 r"));
        Assert.Equal(DraftDirection.Tighten, D("secret:k", null, "declared"));
        Assert.Equal(DraftDirection.Loosen, D("authority:k", "Server Full Economy", "Client Full Economy"));
        Assert.Equal(DraftDirection.Neutral, D("environment:app", "1", "2"));
        Assert.Equal(DraftDirection.Loosen, D("unknown:x", null, "1"));
    }
}
