using System.Text.Json.Nodes;
using Custos.Core.Util;
using Custos.Verification.Agents;
using Custos.Web.Agents;

namespace Custos.Web.SocketIO.Tests;

/// <summary>
/// Claude Code 以外のエージェント（Codex CLI、Gemini CLI）の起動と出力の読み方、役ごとの道具の読み替え、
/// 作業用の複製の指示のファイルを起動の間だけ隠すこと（設計書 第12.6節）。
/// </summary>
public sealed class AgentLauncherTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-launcher-" + Guid.NewGuid().ToString("N"));

    public AgentLauncherTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ClaudeToolNamesStayAsBefore()
    {
        // 以前の探索役と修正役の --tools と同じ
        Assert.Equal(["Bash", "Read", "Glob", "Grep", "Write"], ClaudeCodeLauncher.ToolNames(AgentTools.Explore));
        Assert.Equal(["Bash", "Read", "Edit", "Write", "Glob", "Grep"], ClaudeCodeLauncher.ToolNames(AgentTools.Change));
        Assert.Empty(ClaudeCodeLauncher.ToolNames(AgentTools.None));
    }

    [Fact]
    public void CodexGetsOnlyTheKeyNameAndReadsThePromptFromStdin()
    {
        var args = WebAgentSandbox.CommandLine("p-sandbox", CodexLauncher.Command("gpt-6-codex", tools: true)).ToList();
        Assert.Equal(["exec", "-i", "-e", "CODEX_API_KEY"], args.Take(4));
        Assert.Contains("CODEX_HOME=" + CodexLauncher.Home, args);
        Assert.Contains("HTTPS_PROXY=http://egress:3128", args);
        Assert.Equal(["codex", "exec", "--json", "--ephemeral"], args.Skip(args.IndexOf("p-sandbox") + 1).Take(4));
        Assert.Contains("--ignore-user-config", args);
        Assert.Contains("--dangerously-bypass-approvals-and-sandbox", args);
        Assert.DoesNotContain("--output-schema", args);
        Assert.Equal("gpt-6-codex", args[args.IndexOf("-m") + 1]);
        Assert.Equal("-", args[^1]);

        // 道具なしの役：シェルの道具を外し、読むだけ
        var none = WebAgentSandbox.CommandLine("p-sandbox", CodexLauncher.Command(null, tools: false, execUser: "0")).ToList();
        Assert.Equal(["exec", "-i", "-u", "0", "-e", "IS_SANDBOX=1"], none.Take(6));
        Assert.DoesNotContain("--dangerously-bypass-approvals-and-sandbox", none);
        Assert.Equal("read-only", none[none.IndexOf("--sandbox") + 1]);
        Assert.Contains("shell_tool", none);
        Assert.DoesNotContain("-m", none);
    }

    [Fact]
    public void CodexOutputGivesTheLastAgentMessageAndTheTokens()
    {
        var jsonl = string.Join('\n',
            """{"type":"thread.started","thread_id":"t1"}""",
            """{"type":"turn.started"}""",
            """{"type":"item.completed","item":{"id":"item_1","type":"command_execution","command":"ls","status":"completed"}}""",
            """{"type":"item.completed","item":{"id":"item_2","type":"agent_message","text":"途中の説明"}}""",
            """{"type":"item.completed","item":{"id":"item_3","type":"agent_message","text":"結果です\n{\"verdict\":\"bug\",\"reason\":\"seq 3\"}"}}""",
            """{"type":"turn.completed","usage":{"input_tokens":1200,"cached_input_tokens":300,"output_tokens":80}}""",
            "not json");
        var result = CodexLauncher.ParseOutput(jsonl, 12.5, "t.txt");
        Assert.True(result.Ok);
        Assert.Equal("bug", result.Structured?["verdict"]?.ToString());
        Assert.Equal(1200, result.Cost.InputTokens);
        Assert.Equal(80, result.Cost.OutputTokens);
        Assert.Null(result.Cost.Usd);
        Assert.Equal(12.5, result.Cost.Seconds);

        var failed = CodexLauncher.ParseOutput("""{"type":"turn.failed","error":{"message":"quota exceeded"}}""", 1, null);
        Assert.False(failed.Ok);
        Assert.Contains("quota exceeded", failed.Error, StringComparison.Ordinal);
        Assert.False(CodexLauncher.ParseOutput("""{"type":"turn.completed"}""", 1, null).Ok);
    }

    [Fact]
    public void GeminiSettingsLimitToolsAndIgnoreContextFiles()
    {
        var explore = JsonNode.Parse(GeminiCliLauncher.Settings(AgentTools.Explore)) as JsonObject;
        var core = (explore?["tools"]?["core"] as JsonArray ?? []).Select(n => n?.ToString()).ToList();
        Assert.Equal(["run_shell_command", "read_file", "list_directory", "glob", "grep_search", "write_file"], core);
        var excluded = (explore?["tools"]?["exclude"] as JsonArray ?? []).Select(n => n?.ToString()).ToList();
        Assert.Contains("replace", excluded);
        Assert.Contains("google_web_search", excluded);
        Assert.DoesNotContain("run_shell_command", excluded);
        Assert.Equal("CUSTOS-NO-CONTEXT-FILE.md", explore?["context"]?["fileName"]?[0]?.ToString());
        Assert.False(explore?["privacy"]?["usageStatisticsEnabled"]?.GetValue<bool>());

        var none = JsonNode.Parse(GeminiCliLauncher.Settings(AgentTools.None)) as JsonObject;
        Assert.Equal(0, (none?["tools"]?["core"] as JsonArray)?.Count);
        Assert.Equal(GeminiCliLauncher.KnownTools.Count, (none?["tools"]?["exclude"] as JsonArray)?.Count);
    }

    [Fact]
    public void GeminiArgumentsAndOutput()
    {
        var args = WebAgentSandbox.CommandLine("p-sandbox", GeminiCliLauncher.Command("gemini-3-pro", tools: true)).ToList();
        Assert.Equal(["exec", "-i", "-e", "GEMINI_API_KEY"], args.Take(4));
        Assert.Contains("GEMINI_CLI_HOME=" + GeminiCliLauncher.Home, args);
        Assert.Equal("json", args[args.IndexOf("--output-format") + 1]);
        Assert.Equal("yolo", args[args.IndexOf("--approval-mode") + 1]);
        Assert.Equal("gemini-3-pro", args[args.IndexOf("--model") + 1]);
        Assert.Equal(GeminiCliLauncher.PromptSuffix, args[^1]);
        Assert.DoesNotContain("--approval-mode", WebAgentSandbox.CommandLine("p-sandbox", GeminiCliLauncher.Command(null, tools: false)));

        var output = """
            Loaded cached credentials.
            {
              "response": "{\"decision\":\"refuted\",\"reason\":\"記録と合わない\"}",
              "stats": {"models": {"gemini-3-pro": {"tokens": {"prompt": 900, "candidates": 40, "total": 940}}}}
            }
            """;
        var result = GeminiCliLauncher.ParseOutput(output, 3, null);
        Assert.True(result.Ok);
        Assert.Equal("refuted", result.Structured?["decision"]?.ToString());
        Assert.Equal(900, result.Cost.InputTokens);
        Assert.Equal(40, result.Cost.OutputTokens);
        Assert.Null(result.Cost.Usd);

        var failed = GeminiCliLauncher.ParseOutput("""{"error":{"type":"ApiError","message":"API key not valid"}}""", 1, null);
        Assert.False(failed.Ok);
        Assert.Contains("API key not valid", failed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCombinedPromptCarriesTheRoleAndTheShapeOfTheAnswer()
    {
        var request = new AgentRunRequest("verifier", null, "あなたは検証役です。", AgentTools.None, RolePrompts.VerdictSchema, "記録：…", "t.txt");
        var text = AgentLaunchers.CombinedPrompt(request);
        Assert.True(text.IndexOf("あなたは検証役です。", StringComparison.Ordinal) < text.IndexOf("記録：…", StringComparison.Ordinal));
        Assert.Contains("\"verdict\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("答えの形", AgentLaunchers.CombinedPrompt(request with { JsonSchema = null }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InstructionFilesAreHiddenDuringTheRunAndRestoredAfter()
    {
        var repo = Path.Combine(_dir, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        await Git(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, "CLAUDE.md"), "開発エージェントへの指示（custos の節）");
        File.WriteAllText(Path.Combine(repo, "AGENTS.md"), "Codex への指示");
        File.WriteAllText(Path.Combine(repo, "src", "GEMINI.md"), "Gemini への指示");
        File.WriteAllText(Path.Combine(repo, "src", "a.ts"), "export const a = 1;");
        await Git(repo, "add", "-A");
        await Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "-m", "init");

        // 前の役が置いたもの
        Directory.CreateDirectory(Path.Combine(repo, ".codex"));
        File.WriteAllText(Path.Combine(repo, ".codex", "config.toml"), "x = 1");

        var hidden = await InstructionFiles.HideAsync(repo, CancellationToken.None);
        Assert.False(File.Exists(Path.Combine(repo, "CLAUDE.md")));
        Assert.False(File.Exists(Path.Combine(repo, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(repo, "src", "GEMINI.md")));
        Assert.False(File.Exists(Path.Combine(repo, ".codex", "config.toml")));
        Assert.True(File.Exists(Path.Combine(repo, "src", "a.ts")));

        // 役が同じ場所に指示を作り、別の場所にも置いた
        File.WriteAllText(Path.Combine(repo, "CLAUDE.md"), "次の役への指示");
        File.WriteAllText(Path.Combine(repo, "src", "AGENTS.md"), "次の役への指示");
        await hidden.RestoreAsync(CancellationToken.None);

        Assert.Equal("開発エージェントへの指示（custos の節）", File.ReadAllText(Path.Combine(repo, "CLAUDE.md")));
        Assert.Equal("Codex への指示", File.ReadAllText(Path.Combine(repo, "AGENTS.md")));
        Assert.Equal("Gemini への指示", File.ReadAllText(Path.Combine(repo, "src", "GEMINI.md")));
        Assert.False(File.Exists(Path.Combine(repo, "src", "AGENTS.md")));
        var status = await ProcessRunner.RunAsync("git", ["-C", repo, "status", "--porcelain"], timeout: TimeSpan.FromMinutes(1), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, status.StandardOutput.Trim());
        Assert.Contains(hidden.Notes, n => n.StartsWith("removed planted instructions: .codex/config.toml", StringComparison.Ordinal));
        Assert.Contains(hidden.Notes, n => n.Contains("recreated hidden instructions", StringComparison.Ordinal) && n.Contains("CLAUDE.md", StringComparison.Ordinal));
        Assert.Contains(hidden.Notes, n => n.StartsWith("removed instructions the role planted: src/AGENTS.md", StringComparison.Ordinal));
    }

    private static async Task Git(string repo, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", ["-C", repo, .. args], timeout: TimeSpan.FromMinutes(1));
        Assert.True(result.Succeeded, result.StandardError);
    }
}
