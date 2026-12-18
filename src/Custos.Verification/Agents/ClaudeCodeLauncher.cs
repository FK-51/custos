using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Foundations;
using Custos.Core.Util;

namespace Custos.Verification.Agents;

/// <summary>Claude Code の認証の方法。</summary>
public enum ClaudeAuth
{
    /// <summary>使えない。</summary>
    None,

    /// <summary>API キー（ANTHROPIC_API_KEY）。--bare で起動する。</summary>
    ApiKey,

    /// <summary>
    /// Claude のログイン（サブスクリプション）。--bare は OAuth を読まないので使えない。アクセストークンだけを CLAUDE_CODE_OAUTH_TOKEN で渡し、
    /// リフレッシュトークンはサンドボックスに渡さない（中で更新されて、ホストのログインが無効になることを避ける）。
    /// </summary>
    OAuth,
}

/// <summary>
/// Claude Code の起動（設計書 第12.6節「AIエージェントの起動」、第18.9節）。
/// - サンドボックスのコンテナの中で、非対話モード（-p）で起動する。API キーなら --bare（作業ディレクトリのフックや指示（CLAUDE.md）、MCP を読まない）。
///   ログイン（OAuth）なら --bare が使えないので、設定は利用者の分だけ読む（--setting-sources user。作業ディレクトリの .claude の設定とフックは読まない）。
///   指示のファイル（CLAUDE.md など）は、共通の手順で起動の間だけ隠す（<see cref="InstructionFiles"/>）。
/// - 役割ごとの指示、モデル、使えるツール（--tools）、予算は、フレームワークが起動時に明示的に渡す。依頼は標準入力で渡す。
/// - 結果は構造化した形（--output-format json、--json-schema）で受け取り、費用をレポートのコスト欄に記録する。
/// - モデルの API への通信は、出口のプロキシ（許可した宛先だけ）を通す。鍵やトークンは起動したプロセスにだけ環境変数で渡し、ファイルに残さない。
/// </summary>
public sealed class ClaudeCodeLauncher : SandboxAgentLauncher
{
    /// <summary>トークンの残りがこれより短ければ、起動の前にホストの claude で更新する。</summary>
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(30);

    /// <summary>作る。</summary>
    public ClaudeCodeLauncher(IPlatform platform)
        : base(platform)
    {
    }

    /// <summary>作る（検証環境の外のサンドボックス）。</summary>
    public ClaudeCodeLauncher(IAgentSandbox sandbox, AgentsConfig? agents)
        : base(sandbox, agents)
    {
    }

    /// <inheritdoc />
    public override string Agent => AgentNames.ClaudeCode;

    /// <inheritdoc />
    protected override string Executable => "claude";

    /// <summary>ログインの資格情報のファイル（CUSTOS_CLAUDE_CREDENTIALS。既定は ~/.claude/.credentials.json）。</summary>
    public static string CredentialsPath =>
        Environment.GetEnvironmentVariable("CUSTOS_CLAUDE_CREDENTIALS") is { Length: > 0 } path
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    /// <summary>使う認証の方法。API キーがあればそれを、なければログイン（CLAUDE_CODE_OAUTH_TOKEN か資格情報のファイル）を使う。</summary>
    public static ClaudeAuth Auth =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")) ? ClaudeAuth.ApiKey
        : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN")) || File.Exists(CredentialsPath) ? ClaudeAuth.OAuth
        : ClaudeAuth.None;

    /// <summary>道具の名前（Claude Code の --tools）。</summary>
    public static IReadOnlyList<string> ToolNames(IReadOnlyList<AgentTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.SelectMany(t => t switch
        {
            AgentTool.Shell => (string[])["Bash"],
            AgentTool.Read => ["Read"],
            AgentTool.Search => ["Glob", "Grep"],
            AgentTool.Write => ["Write"],
            AgentTool.Edit => ["Edit"],
            _ => [],
        }).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc />
    protected override string? AuthUnavailable() => Auth == ClaudeAuth.None
        ? $"ANTHROPIC_API_KEY も、Claude のログイン（CLAUDE_CODE_OAUTH_TOKEN、または {CredentialsPath}）もありません"
        : null;

    /// <inheritdoc />
    protected override async Task<SandboxCommand> PrepareAsync(AgentRunRequest request, string? execUser, Dictionary<string, string?> secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secrets);
        var auth = Auth;
        if (auth == ClaudeAuth.OAuth)
        {
            secrets["CLAUDE_CODE_OAUTH_TOKEN"] = await OAuthTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            secrets["ANTHROPIC_API_KEY"] = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        }

        return Command(auth, request.Model, request.SystemPrompt, ToolNames(request.Tools), Agents?.MaxBudgetUsdPerRun, request.JsonSchema, execUser);
    }

    /// <inheritdoc />
    protected override string StandardInput(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Prompt;
    }

    /// <inheritdoc />
    protected override IEnumerable<string> TranscriptNotes(AgentRunRequest request) => ["auth: " + Auth];

    /// <inheritdoc />
    protected override AgentRunResult Parse(string standardOutput, double seconds, string transcriptPath) => ParseOutput(standardOutput, seconds, transcriptPath);

    /// <summary>--output-format json の出力を読む（result、structured_output、is_error、total_cost_usd、usage）。</summary>
    public static AgentRunResult ParseOutput(string standardOutput, double seconds, string? transcriptPath)
    {
        JsonObject output;
        try
        {
            output = JsonNode.Parse(standardOutput) as JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return AgentRunResult.Failed("Claude Code の出力が JSON ではありません：" + AgentLaunchers.Tail(standardOutput), seconds, transcriptPath);
        }

        var cost = new TrialCost(
            output["total_cost_usd"]?.GetValue<double>() ?? 0,
            seconds,
            output["usage"]?["input_tokens"]?.GetValue<long>(),
            output["usage"]?["output_tokens"]?.GetValue<long>());
        var text = output["result"]?.ToString();
        var structured = output["structured_output"]?.DeepClone() ?? AgentLaunchers.ExtractJson(text);
        var isError = output["is_error"]?.GetValue<bool>() == true;
        return new AgentRunResult(!isError, isError ? text : null, text, structured, cost, transcriptPath);
    }

    /// <summary>資格情報のファイルから、アクセストークンと期限を読む。読めなければ null。</summary>
    public static (string Token, DateTimeOffset ExpiresAt)? ReadCredentials(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var oauth = JsonNode.Parse(File.ReadAllText(path))?["claudeAiOauth"];
            if (oauth?["accessToken"]?.ToString() is not { Length: > 0 } token)
            {
                return null;
            }

            var expires = oauth["expiresAt"]?.GetValue<long>() is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : DateTimeOffset.MaxValue;
            return (token, expires);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// ログインのアクセストークン。CLAUDE_CODE_OAUTH_TOKEN があればそれ。なければ資格情報のファイルから読み、期限が近ければ、
    /// ホストの claude を空のディレクトリで1回だけ短く動かして更新させてから読み直す（更新はホストの claude に任せる）。
    /// </summary>
    public static async Task<string> OAuthTokenAsync(CancellationToken cancellationToken)
    {
        if (Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN") is { Length: > 0 } fromEnvironment)
        {
            return fromEnvironment;
        }

        var path = CredentialsPath;
        if (ReadCredentials(path) is { } current && current.ExpiresAt - DateTimeOffset.UtcNow > RefreshMargin)
        {
            return current.Token;
        }

        var empty = Path.Combine(Path.GetTempPath(), "custos-claude-refresh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            await ProcessRunner.RunAsync("claude", ["-p", "--model", "claude-haiku-5-5", "--setting-sources", "user", "--no-session-persistence", "--tools", string.Empty, "Reply with OK"], null, empty, null, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }

        return ReadCredentials(path) is { } refreshed && refreshed.ExpiresAt > DateTimeOffset.UtcNow
            ? refreshed.Token
            : throw new CustosException($"Claude のログインのトークンを更新できません（{path}）。ホストで claude を起動してログインし直してください");
    }

    /// <summary>起動のコマンド（サンドボックスで動かす）。指示（プロンプト）は含めず、標準入力で渡す。</summary>
    /// <param name="execUser">サンドボックスの中で動かす利用者（<see cref="IAgentSandbox.UserAsync"/>）。null ならサンドボックスの既定。</param>
    public static SandboxCommand Command(ClaudeAuth auth, string? model, string systemPrompt, IReadOnlyList<string> tools, double? maxBudgetUsd, string? jsonSchema, string? execUser = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var environment = new List<string> { auth == ClaudeAuth.OAuth ? "CLAUDE_CODE_OAUTH_TOKEN" : "ANTHROPIC_API_KEY", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1" };
        var args = new List<string> { "claude", "-p" };
        args.AddRange(auth == ClaudeAuth.OAuth ? ["--setting-sources", "user"] : ["--bare"]);
        args.AddRange(["--output-format", "json", "--no-session-persistence", "--strict-mcp-config", "--permission-mode", "bypassPermissions", "--append-system-prompt", systemPrompt]);

        // 使えるツールそのものを絞る（--allowedTools は許可を省くだけで、ほかのツールも使える）。空ならツールなし
        args.Add("--tools");
        args.Add(string.Join(",", tools));
        if (tools.Count > 0)
        {
            args.Add("--allowedTools");
            args.Add(string.Join(",", tools));
        }

        if (model != null)
        {
            args.Add("--model");
            args.Add(model);
        }

        if (maxBudgetUsd is { } budget)
        {
            args.Add("--max-budget-usd");
            args.Add(budget.ToString("0.##", CultureInfo.InvariantCulture));
        }

        if (jsonSchema != null)
        {
            args.Add("--json-schema");
            args.Add(jsonSchema);
        }

        return new SandboxCommand(execUser, environment, SandboxCommand.Workspace, args, Egress: true, Input: true);
    }
}
