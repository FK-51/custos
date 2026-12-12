using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Judging;
using Custos.Core.Util;
using Custos.Verification.Agents;
using Custos.Web.Agents;
using Custos.Verification.Calibration;
using Custos.Web.SocketIO.Calibration;

namespace Custos.Web.SocketIO.Tests;

/// <summary>
/// Claude Code の起動（設計書 第12.6節）。API キーなら --bare、ログイン（OAuth）なら --bare なしで、設定は利用者の分だけ読む。
/// 検証役に渡す証拠の形と、修正役に渡す再現の手がかり。
/// </summary>
public sealed class ClaudeLauncherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-claude-" + Guid.NewGuid().ToString("N"));

    public ClaudeLauncherTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ApiKeyRunsBareAndOAuthReadsOnlyUserSettings()
    {
        var bare = Line(ClaudeCodeLauncher.Command(ClaudeAuth.ApiKey, "claude-haiku-5-5", "指示", ["Read"], 2, null));
        Assert.Contains("--bare", bare);
        Assert.Contains("ANTHROPIC_API_KEY", bare);
        Assert.DoesNotContain("CLAUDE_CODE_OAUTH_TOKEN", bare);

        var oauth = Line(ClaudeCodeLauncher.Command(ClaudeAuth.OAuth, "claude-fable-5-2", "指示", ["Bash", "Read"], null, "{}"));
        Assert.DoesNotContain("--bare", oauth);
        Assert.Contains("CLAUDE_CODE_OAUTH_TOKEN", oauth);
        Assert.DoesNotContain("ANTHROPIC_API_KEY", oauth);
        var sources = oauth.ToList().IndexOf("--setting-sources");
        Assert.Equal("user", oauth[sources + 1]);
        Assert.Equal("Bash,Read", oauth[oauth.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("claude-fable-5-2", oauth[oauth.ToList().IndexOf("--model") + 1]);
    }

    [Fact]
    public void NoToolsMeansAnEmptyToolsListAndThePromptIsNotAnArgument()
    {
        var args = Line(ClaudeCodeLauncher.Command(ClaudeAuth.OAuth, null, "指示", [], null, null));
        Assert.Equal(string.Empty, args[args.ToList().IndexOf("--tools") + 1]);
        Assert.DoesNotContain("--allowedTools", args);

        // 指示（プロンプト）は標準入力で渡す。引数の最後は claude の選択肢で終わる
        Assert.Equal(string.Empty, args[^1]);
    }

    [Fact]
    public void RootInTheSandboxDeclaresItselfAsASandbox()
    {
        // rootless の Docker：/workspace がコンテナの中で root の持ち物に見えるので、root で動かす。Claude Code は IS_SANDBOX=1 がないと root での起動を断る
        var root = Line(ClaudeCodeLauncher.Command(ClaudeAuth.OAuth, null, "指示", ["Edit"], null, null, "0")).ToList();
        Assert.Equal(["exec", "-i", "-u", "0", "-e", "IS_SANDBOX=1"], root.Take(6));
        Assert.True(root.IndexOf("p-sandbox") > root.IndexOf("IS_SANDBOX=1"));

        var image = Line(ClaudeCodeLauncher.Command(ClaudeAuth.OAuth, null, "指示", ["Edit"], null, null));
        Assert.DoesNotContain("-u", image);
        Assert.DoesNotContain("IS_SANDBOX=1", image);
        Assert.Equal(["-u", "1000"], WebAgentSandbox.UserArguments("1000"));
    }

    [Fact]
    public void CredentialsAreReadWithTheirExpiry()
    {
        var path = Path.Combine(_dir, "credentials.json");
        File.WriteAllText(path, """{"claudeAiOauth":{"accessToken":"sk-ant-oat01-test","refreshToken":"r","expiresAt":1795168486810}}""");
        var read = ClaudeCodeLauncher.ReadCredentials(path);
        Assert.NotNull(read);
        Assert.Equal("sk-ant-oat01-test", read.Value.Token);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1795168486810), read.Value.ExpiresAt);

        File.WriteAllText(path, """{"other":{}}""");
        Assert.Null(ClaudeCodeLauncher.ReadCredentials(path));
        Assert.Null(ClaudeCodeLauncher.ReadCredentials(Path.Combine(_dir, "none.json")));
    }

    [Fact]
    public async Task PlantedInstructionsAreUntrackedClaudeFilesOnly()
    {
        var repo = Path.Combine(_dir, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await Git(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, "CLAUDE.md"), "アプリの指示（リポジトリにある）");
        File.WriteAllText(Path.Combine(repo, "src", "a.ts"), "export const a = 1;");
        await Git(repo, "add", "-A");
        await Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "init");

        // 後から置かれたもの
        File.WriteAllText(Path.Combine(repo, "src", "CLAUDE.md"), "次の役への指示");
        Directory.CreateDirectory(Path.Combine(repo, ".claude"));
        File.WriteAllText(Path.Combine(repo, ".claude", "settings.json"), "{}");
        File.WriteAllText(Path.Combine(repo, "src", "b.ts"), "export const b = 2;");

        var planted = (await InstructionFiles.PlantedAsync(repo, CancellationToken.None)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal([".claude/settings.json", "src/CLAUDE.md"], planted);
    }

    [Fact]
    public void EvidenceKeepsSocketEventsNamesConnectionsAndRespectsTheRange()
    {
        Fact[] lines =
        [
            TestFacts.Opened(1, "A"),
            TestFacts.Message(2, "2026-11-28T17:24:24.41+00:00", "A", MessageDirection.ToApp, MessageChannel.Frame, "connect", "null"),
            TestFacts.Message(3, "2026-11-28T17:24:24.50+00:00", "A", MessageDirection.FromApp, MessageChannel.Event, "yourTurn", """[{"choices":[2],"kind":"draw"}]"""),
            TestFacts.Message(4, "2026-11-28T17:24:24.60+00:00", "B", MessageDirection.ToApp, MessageChannel.Event, "playerChoice", """[{"choice":2}]"""),
            TestFacts.Message(5, "2026-11-28T17:24:24.70+00:00", "A", MessageDirection.FromApp, MessageChannel.Response, null, "[true]"),
            TestFacts.Message(6, "2026-11-28T17:24:24.80+00:00", "A", MessageDirection.FromApp, MessageChannel.Event, "late", "[]"),
        ];
        var text = EvidenceText.Build(lines, 2, 5, 10_000);
        Assert.Contains("3 17:24:24.500 接続1 ←サーバー yourTurn [{\"choices\":[2],\"kind\":\"draw\"}]", text, StringComparison.Ordinal);
        Assert.Contains("4 17:24:24.600 接続2 →サーバー playerChoice", text, StringComparison.Ordinal);
        Assert.Contains("5 17:24:24.700 接続1 ←サーバー （確認応答） [true]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("late", text, StringComparison.Ordinal);
        Assert.DoesNotContain("open", text, StringComparison.Ordinal);
    }

    [Fact]
    public void EvidenceTruncatesLongArgumentsAndStopsAtTheLimit()
    {
        var big = new string('x', 2000);
        var lines = Enumerable.Range(1, 50).Select(i => (Fact)TestFacts.Message(i, "2026-11-28T17:24:24+00:00", "A", MessageDirection.FromApp, MessageChannel.Event, "gameStateUpdate", $$"""["{{big}}"]""")).ToList();
        var text = EvidenceText.Build(lines, 0, null, 3_000);
        Assert.Contains("…（切り詰め）", text, StringComparison.Ordinal);
        Assert.True(text.Length < 3_200, $"長さ {text.Length}");
        Assert.Contains("件は、記録が長いため省略", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReproductionGivesTheSymptomAndTheExplorersActions()
    {
        var finding = Finding.Create("explorer", "report_bug", Severity.High, 1, "exploration", "探索で見つかった不具合（card:5:normal:effect）：下痢で2枚引かされた", null, [], "card:5:normal:effect");
        var other = Finding.Create("bot", "stalled", Severity.High, 1, "game_stall", "対局が進まない", null, [], "x");
        var report = new TrialReport("L01-01", "card:5:normal:effect", "explorer", "claude-code", "claude-fable-5-2", "agent",
            [new TrialAction("alice", "playerChoice", [JsonValue.Create(5)])], "bug", [], "r", new TrialCost(0, 0, null, null), "下痢で2枚", new Dictionary<string, string>(), "s", 0, 1);
        var text = FixHandoff.Reproduction("BUG-0100", [(finding.Fingerprint, "BUG-0100", true), (other.Fingerprint, "BUG-0101", true)], [finding, other], [report]);
        Assert.Contains("症状：探索で見つかった不具合（card:5:normal:effect）：下痢で2枚引かされた", text, StringComparison.Ordinal);
        Assert.Contains("playerChoice", text, StringComparison.Ordinal);
        Assert.DoesNotContain("対局が進まない", text, StringComparison.Ordinal);
        Assert.Contains("症状の記録が見つからない", FixHandoff.Reproduction("BUG-0999", [], [finding], []), StringComparison.Ordinal);
    }

    [Fact]
    public void StepsMatchThroughEverySocketIdOfAUser()
    {
        // 探索役が対局ごとに接続を作り直した：A は s1 と s3、B は s2（接続 e1〜e3 にアプリが付けた識別子）
        var eio = new Dictionary<string, string>(StringComparer.Ordinal) { ["e1"] = "s1", ["e2"] = "s2", ["e3"] = "s3" };
        var records = new[]
        {
            Sent(1, "e1", "registPlayer", """[{"name":"ExpA"}]"""),
            Sent(2, "e2", "registPlayer", """[{"name":"ExpB"}]"""),
            Sent(3, "e3", "registPlayer", """[{"name":"ExpA"}]"""),
            Sent(4, "e3", "playerChoice", "[5]"),
        };
        var actions = new List<TrialAction>
        {
            new("A", "registPlayer", [JsonNode.Parse("""{"name":"ExpA"}""")]),
            new("B", "registPlayer", [JsonNode.Parse("""{"name":"ExpB"}""")]),
            new("A", "playerChoice", [JsonValue.Create(5)]),
        };

        var both = ReportChecker.MatchSteps(actions, new Dictionary<string, string> { ["A"] = "s1, s3", ["B"] = "s2" }, eio, records);
        Assert.Equal(3, both.Matched);
        Assert.Empty(both.Unmapped);

        // 最初の接続だけだと、2局目の操作は照合できない
        Assert.Equal(2, ReportChecker.MatchSteps(actions, new Dictionary<string, string> { ["A"] = "s1", ["B"] = "s2" }, eio, records).Matched);

        // 他人の接続から送られた操作は数えない
        Assert.Equal(1, ReportChecker.MatchSteps(actions, new Dictionary<string, string> { ["A"] = "s2", ["B"] = "s2" }, eio, records).Matched);

        // 名前の説明を書いた（2026-11-29 の最初の試行）：照合できず、どの利用者かが分かる
        var described = ReportChecker.MatchSteps(actions, new Dictionary<string, string> { ["A"] = "ExpA（ルーム作成者）", ["B"] = "ExpB（参加者）" }, eio, records);
        Assert.Equal(0, described.Matched);
        Assert.Equal(["A", "B"], described.Unmapped);
    }

    [Fact]
    public void ExplorerAndAttackerAreToldToWriteSocketIds()
    {
        // ドライバが渡す断片（Socket.IO なら socket.id）で書く。断片がなければ、プロトコルによらない書き方
        var hints = new DriverAgentHints("Socket.IO のクライアントは require('socket.io-client') で使えます（{ path: '/socket.io', addTrailingSlash: false }）。", "socket.id");
        Assert.Contains(RolePrompts.UsersRule(hints), RolePrompts.Explorer("http://edge", hints), StringComparison.Ordinal);
        Assert.Contains(RolePrompts.UsersRule(hints), RolePrompts.Attacker("http://edge", hints), StringComparison.Ordinal);
        Assert.Contains("その利用者の接続の socket.id（接続した後の socket.id の値そのもの）", RolePrompts.UsersRule(hints), StringComparison.Ordinal);
        Assert.Contains("- アプリは http://edge で動いています。Socket.IO のクライアントは require('socket.io-client') で使えます（{ path: '/socket.io', addTrailingSlash: false }）。\n", RolePrompts.Explorer("http://edge", hints), StringComparison.Ordinal);
        Assert.DoesNotContain("socket", RolePrompts.Explorer("http://edge"), StringComparison.OrdinalIgnoreCase);
        var required = JsonNode.Parse(RolePrompts.ReportSchema(hints))?["required"] as JsonArray ?? [];
        Assert.Contains("users", required.Select(n => n?.GetValue<string>()));
        Assert.Contains("その接続の socket.id。", RolePrompts.ReportSchema(hints), StringComparison.Ordinal);
    }

    [Fact]
    public void ReproductionFromAReportKeepsTheNotesAndCutsLongActions()
    {
        var actions = Enumerable.Range(1, 500).Select(i => new TrialAction("A", "playerChoice", [JsonValue.Create(i)])).ToList();
        var report = new TrialReport("L01-04", "free:L01-04", "explorer", "claude-code", "claude-fable-5-2", "agent", actions, "bug", [], "r", new TrialCost(0, 0, null, null), "要約：降参すると結果の通知が2回届く\n詳しく", new Dictionary<string, string>(), "s", 0, 1) { BugIds = ["BUG-0042"] };
        var text = FixHandoff.ReproductionFromReport("BUG-0042", "題名", null, report, 2_000);
        Assert.Contains("要約：降参すると結果の通知が2回届く", text, StringComparison.Ordinal);
        Assert.Contains("以降は省略", text, StringComparison.Ordinal);
        Assert.True(text.Length < 2_400, $"長さ {text.Length}");

        // レポートがなければ登録簿の題名
        Assert.Contains("症状：題名", FixHandoff.ReproductionFromReport("BUG-0042", "題名", "詳細", null), StringComparison.Ordinal);
    }

    [Fact]
    public void TheReportOfABugIsFoundByIdOrByTargetAndTime()
    {
        var runs = Path.Combine(_dir, "runs");
        TrialReport Report(string trial, string target, string result, string notes, params string[] bugs) =>
            new(trial, target, "explorer", "claude-code", "m", "agent", [], result, [], "r", new TrialCost(0, 0, null, null), notes, new Dictionary<string, string>(), "s", 0, 1) { BugIds = bugs };
        void Write(string run, DateTimeOffset started, TrialReport report)
        {
            var dir = Path.Combine(runs, run, "trials", report.TrialId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(runs, run, "run.json"), $$"""{"id":"{{run}}","started_at":"{{started:O}}"}""");
            File.WriteAllText(Path.Combine(dir, "report.json"), System.Text.Json.JsonSerializer.Serialize(report, Json.Options));
        }

        var t0 = DateTimeOffset.Parse("2026-11-29T08:27:00+00:00", System.Globalization.CultureInfo.InvariantCulture);
        Write("000169-loop", t0, Report("L01-04", "free:L01-04", "bug", "降参で通知が2回"));            // 以前のループ：ファイルに ID がない
        Write("000171-loop", t0.AddHours(2), Report("L01-04", "free:L01-04", "bug", "後の実行"));       // 後の実行の、同じ名前の試行
        Write("000172-loop", t0.AddHours(3), Report("L01-02", "card:3/normal/effect_result", "bug", "id あり", "BUG-0050"));

        Assert.Equal("L01-02", FixHandoff.FindReportForBug(runs, "BUG-0050", null, t0)?.TrialId);
        var old = FixHandoff.FindReportForBug(runs, "BUG-0042", "探索で見つかった不具合（free:L01-04）：【重要…", t0.AddMinutes(19));
        Assert.NotNull(old);
        Assert.Equal("降参で通知が2回", old.Notes);
        Assert.Null(FixHandoff.FindReportForBug(runs, "BUG-0042", "探索で見つかった不具合（free:L01-04）：…", t0.AddMinutes(-5)));
        Assert.Null(FixHandoff.FindReportForBug(runs, "BUG-0001", "DB への読み書きが失敗する", t0.AddDays(1)));
    }

    [Fact]
    public void FixCommitsSayWhatWasFixed()
    {
        Assert.Equal("fix: 降参すると結果の通知が2回届く（BUG-0042、修正役 claude-code）", FixHandoff.FixSubject("BUG-0042", "探索で見つかった不具合（free:L01-04）：要約：降参すると結果の通知が2回届く\n詳しく", "claude-code"));
        Assert.Equal("fix: identifyResultPage を誰でも送れる（BUG-0043、修正役 claude-code）", FixHandoff.FixSubject("BUG-0043", "identifyResultPage を誰でも送れる", "claude-code"));

        // 要約のない以前の探索のレポート（notes の頭が定型の注意書き）や、題名がないときは ID だけ
        Assert.Equal("fix: BUG-0042 の修正（修正役 claude-code）", FixHandoff.FixSubject("BUG-0042", "探索で見つかった不具合（free:L01-04）：【重要：actions は全量ではありません】…", "claude-code"));
        Assert.Equal("fix: BUG-0001 の修正（修正役 scripted）", FixHandoff.FixSubject("BUG-0001", null, "scripted"));
        Assert.EndsWith("…（BUG-0100、修正役 claude-code）", FixHandoff.FixSubject("BUG-0100", new string('あ', 200), "claude-code"), StringComparison.Ordinal);
    }

    /// <summary>docker exec の引数（Web 群の基盤のサンドボックスでの形）。</summary>
    private static IReadOnlyList<string> Line(SandboxCommand command) => WebAgentSandbox.CommandLine("p-sandbox", command);

    /// <summary>利用者が送ったイベントの事実。</summary>
    private static MessageFact Sent(long seq, string connection, string name, string args)
    {
        var (inline, size, sha) = FactJson.Payload(JsonNode.Parse(args));
        return new MessageFact
        {
            Seq = seq, At = DateTimeOffset.UnixEpoch, Origin = new FactOrigin(RawStreams.Traffic, seq, seq), Direction = MessageDirection.ToApp, Connection = connection,
            Channel = MessageChannel.Event, Name = name, Payload = inline, PayloadSize = size, PayloadSha256 = sha,
        };
    }

    private static async Task Git(string repo, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", ["-C", repo, .. args], timeout: TimeSpan.FromMinutes(1));
        Assert.True(result.Succeeded, result.StandardError);
    }
}
