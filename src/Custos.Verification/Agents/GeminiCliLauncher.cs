using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Foundations;

namespace Custos.Verification.Agents;

/// <summary>
/// Google の Gemini CLI（gemini -p。0.71 の --help と同梱の文書で確かめた選択肢と設定）の起動。共通の手順は <see cref="SandboxAgentLauncher"/>。
/// - 認証は API キーだけ（ホストの GEMINI_API_KEY をコンテナの中の gemini に渡す）。Google のログインと Vertex AI は使わない。
/// - 設定は毎回作り直す空の GEMINI_CLI_HOME に置く。設定のファイル（settings.json）で、使える道具を絞り（tools.core と tools.exclude）、
///   指示のファイル（GEMINI.md）の名前を存在しない名前にして読ませず、利用の統計と遠隔測定を止める。作業用の複製の .gemini などは、共通の手順で隠す。
/// - 役の指示を別に渡す選択肢（GEMINI_SYSTEM_MD）は既定の指示をまるごと置き換えるので使わず、役の指示と依頼を1つの文にして標準入力で渡す。
/// - 答えの形（JSON スキーマ）は文で伝え、答え（response）から JSON を取り出す。
/// - 出力は -o json（response、stats、error）。stats.models の tokens をトークン数にする。利用料（USD）は報告されない。
/// </summary>
public sealed class GeminiCliLauncher : SandboxAgentLauncher
{
    /// <summary>コンテナの中の GEMINI_CLI_HOME（毎回作り直す。設定は その下の .gemini/settings.json）。</summary>
    public const string Home = AgentHome + "/gemini";

    /// <summary>-p に渡す文（標準入力の依頼の後ろに付く）。</summary>
    public const string PromptSuffix = "上の依頼に従ってください。";

    /// <summary>Gemini CLI の組み込みの道具のうち、役に関係するもの（どの役でも使わせないものを含む）。</summary>
    public static readonly IReadOnlyList<string> KnownTools =
        ["run_shell_command", "read_file", "list_directory", "glob", "grep_search", "write_file", "replace", "google_web_search", "web_fetch", "save_memory"];

    /// <summary>作る。</summary>
    public GeminiCliLauncher(IPlatform platform)
        : base(platform)
    {
    }

    /// <summary>作る（検証環境の外のサンドボックス）。</summary>
    public GeminiCliLauncher(IAgentSandbox sandbox, AgentsConfig? agents)
        : base(sandbox, agents)
    {
    }

    /// <inheritdoc />
    public override string Agent => AgentNames.GeminiCli;

    /// <inheritdoc />
    protected override string Executable => "gemini";

    /// <summary>ホストの API キー。</summary>
    public static string? ApiKey => Environment.GetEnvironmentVariable("GEMINI_API_KEY") is { Length: > 0 } key ? key : null;

    /// <summary>道具の名前（Gemini CLI の組み込みの道具）。</summary>
    public static IReadOnlyList<string> ToolNames(IReadOnlyList<AgentTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.SelectMany(t => t switch
        {
            AgentTool.Shell => (string[])["run_shell_command"],
            AgentTool.Read => ["read_file", "list_directory"],
            AgentTool.Search => ["glob", "grep_search"],
            AgentTool.Write => ["write_file"],
            AgentTool.Edit => ["replace"],
            _ => [],
        }).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>コンテナの中に置く設定（settings.json）。</summary>
    public static string Settings(IReadOnlyList<AgentTool> tools)
    {
        var allowed = ToolNames(tools);
        var settings = new JsonObject
        {
            ["tools"] = new JsonObject
            {
                ["core"] = new JsonArray(allowed.Select(t => (JsonNode?)t).ToArray()),
                ["exclude"] = new JsonArray(KnownTools.Except(allowed, StringComparer.Ordinal).Select(t => (JsonNode?)t).ToArray()),
            },
            ["context"] = new JsonObject
            {
                // 指示のファイルを読ませない（役の指示はフレームワークが渡すものだけ。第12.6節）
                ["fileName"] = new JsonArray("CUSTOS-NO-CONTEXT-FILE.md"),
            },
            ["privacy"] = new JsonObject { ["usageStatisticsEnabled"] = false },
            ["telemetry"] = new JsonObject { ["enabled"] = false },
        };
        return settings.ToJsonString();
    }

    /// <inheritdoc />
    protected override string? AuthUnavailable() => ApiKey == null ? "GEMINI_API_KEY がありません（Gemini CLI は API キーで動かします）" : null;

    /// <inheritdoc />
    protected override async Task<SandboxCommand> PrepareAsync(AgentRunRequest request, string? execUser, Dictionary<string, string?> secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secrets);
        secrets["GEMINI_API_KEY"] = ApiKey;
        var settings = new SandboxCommand(execUser, [], null, ["sh", "-c", $"cat > {Home}/.gemini/settings.json"], Egress: false, Input: true);
        var write = await Sandbox.RunAsync(settings, new Dictionary<string, string?>(StringComparer.Ordinal), Settings(request.Tools), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        write.EnsureSuccess("Gemini CLI の設定を置く");
        return Command(request.Model, request.Tools.Count > 0, execUser);
    }

    /// <inheritdoc />
    protected override string StandardInput(AgentRunRequest request) => AgentLaunchers.CombinedPrompt(request);

    /// <inheritdoc />
    protected override IEnumerable<string> TranscriptNotes(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ["tools: " + (request.Tools.Count > 0 ? string.Join(",", ToolNames(request.Tools)) : "none")];
    }

    /// <inheritdoc />
    protected override AgentRunResult Parse(string standardOutput, double seconds, string transcriptPath) => ParseOutput(standardOutput, seconds, transcriptPath);

    /// <summary>起動のコマンド（サンドボックスで動かす）。依頼は標準入力で渡し、-p の文はその後ろに付く。</summary>
    public static SandboxCommand Command(string? model, bool tools, string? execUser = null)
    {
        var args = new List<string> { "gemini", "--output-format", "json" };
        if (tools)
        {
            // 道具の呼び出しを確認なしで通す（使える道具は settings.json で絞ってある）
            args.AddRange(["--approval-mode", "yolo"]);
        }

        if (model != null)
        {
            args.AddRange(["--model", model]);
        }

        args.AddRange(["--prompt", PromptSuffix]);
        return new SandboxCommand(execUser, ["GEMINI_API_KEY", "GEMINI_CLI_HOME=" + Home, "GEMINI_CLI_TRUST_WORKSPACE=true"], SandboxCommand.Workspace, args, Egress: true, Input: true);
    }

    /// <summary>-o json の出力（response、stats、error）を読む。</summary>
    public static AgentRunResult ParseOutput(string standardOutput, double seconds, string? transcriptPath)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        JsonObject? output;
        try
        {
            output = JsonNode.Parse(standardOutput) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            // 前に警告の行が付くことがある
            output = AgentLaunchers.ExtractJson(standardOutput) as JsonObject;
        }

        if (output == null)
        {
            return AgentRunResult.Failed("Gemini CLI の出力が JSON ではありません：" + AgentLaunchers.Tail(standardOutput), seconds, transcriptPath);
        }

        long? input = null;
        long? produced = null;
        foreach (var model in (output["stats"]?["models"] as JsonObject ?? []).Select(p => p.Value))
        {
            input = (input ?? 0) + (Number(model?["tokens"]?["prompt"]) ?? 0);
            produced = (produced ?? 0) + (Number(model?["tokens"]?["candidates"]) ?? 0);
        }

        var cost = new TrialCost(null, seconds, input, produced);
        if (output["error"] is JsonObject error)
        {
            return new AgentRunResult(false, "Gemini CLI が失敗しました：" + (error["message"]?.ToString() ?? error.ToJsonString()), null, null, cost, transcriptPath);
        }

        var text = output["response"]?.ToString();
        return text == null
            ? new AgentRunResult(false, "Gemini CLI の出力に答え（response）がありません", null, null, cost, transcriptPath)
            : new AgentRunResult(true, null, text, AgentLaunchers.ExtractJson(text), cost, transcriptPath);
    }

    private static long? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
}
