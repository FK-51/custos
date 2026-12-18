using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Foundations;

namespace Custos.Verification.Agents;

/// <summary>
/// OpenAI の Codex CLI（codex exec。0.174.0 の --help で確かめた選択肢）の起動。共通の手順は <see cref="SandboxAgentLauncher"/>。
/// - 認証は API キーだけ（ホストの CODEX_API_KEY か OPENAI_API_KEY を、コンテナの中の codex に CODEX_API_KEY で渡す）。ChatGPT のログインは使わない。
/// - 設定と記憶は毎回作り直す空の CODEX_HOME に置き、利用者の設定（--ignore-user-config）と実行の規則（--ignore-rules）を読まない。
///   セッションのファイルも残さない（--ephemeral）。作業用の複製の AGENTS.md などは、共通の手順で隠す。
/// - 役の指示を別に渡す選択肢がないので、役の指示と依頼を1つの文にして標準入力で渡す（codex exec -）。
/// - 答えの形（JSON スキーマ）は文で伝え、最後の返答から JSON を取り出す。--output-schema は使わない
///   （OpenAI の厳密なスキーマの決まり（additionalProperties: false、すべての項目が必須）に、役の答えの形が合わないため）。
/// - 道具：Codex は道具を1つずつは絞れない。道具なしの役（検証役、仲裁役）は、シェルの道具を外し（--disable shell_tool）、読むだけのサンドボックスにする。
///   道具を使う役は、コンテナがサンドボックスなので、Codex 自身のサンドボックスと確認を省く（--dangerously-bypass-approvals-and-sandbox）。
/// - 出力は JSON Lines（--json）。最後の agent_message を答え、turn.completed の usage をトークン数にする。利用料（USD）は報告されない。
/// </summary>
public sealed class CodexLauncher : SandboxAgentLauncher
{
    /// <summary>コンテナの中の CODEX_HOME（毎回作り直す）。</summary>
    public const string Home = AgentHome + "/codex";

    /// <summary>外す機能（コンテナの中で使えないもの、外に出るもの、ほかの指示を読み込むもの）。</summary>
    public static readonly IReadOnlyList<string> DisabledFeatures = ["hooks", "plugins", "apps", "browser_use", "computer_use", "in_app_browser", "image_generation"];

    /// <summary>作る。</summary>
    public CodexLauncher(IPlatform platform)
        : base(platform)
    {
    }

    /// <summary>作る（検証環境の外のサンドボックス）。</summary>
    public CodexLauncher(IAgentSandbox sandbox, AgentsConfig? agents)
        : base(sandbox, agents)
    {
    }

    /// <inheritdoc />
    public override string Agent => AgentNames.Codex;

    /// <inheritdoc />
    protected override string Executable => "codex";

    /// <summary>ホストの API キー（CODEX_API_KEY、なければ OPENAI_API_KEY）。</summary>
    public static string? ApiKey =>
        Environment.GetEnvironmentVariable("CODEX_API_KEY") is { Length: > 0 } codex ? codex
        : Environment.GetEnvironmentVariable("OPENAI_API_KEY") is { Length: > 0 } openai ? openai
        : null;

    /// <inheritdoc />
    protected override string? AuthUnavailable() => ApiKey == null ? "CODEX_API_KEY も OPENAI_API_KEY もありません（Codex は API キーで動かします）" : null;

    /// <inheritdoc />
    protected override Task<SandboxCommand> PrepareAsync(AgentRunRequest request, string? execUser, Dictionary<string, string?> secrets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(secrets);
        secrets["CODEX_API_KEY"] = ApiKey;
        return Task.FromResult(Command(request.Model, request.Tools.Count > 0, execUser));
    }

    /// <inheritdoc />
    protected override string StandardInput(AgentRunRequest request) => AgentLaunchers.CombinedPrompt(request);

    /// <inheritdoc />
    protected override IEnumerable<string> TranscriptNotes(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return [request.Tools.Count > 0 ? "tools: all (codex cannot limit tools one by one)" : "tools: none (shell_tool disabled, read-only sandbox)"];
    }

    /// <inheritdoc />
    protected override AgentRunResult Parse(string standardOutput, double seconds, string transcriptPath) => ParseOutput(standardOutput, seconds, transcriptPath);

    /// <summary>起動のコマンド（サンドボックスで動かす）。依頼は標準入力で渡す（最後の引数 -）。</summary>
    public static SandboxCommand Command(string? model, bool tools, string? execUser = null)
    {
        var args = new List<string> { "codex", "exec", "--json", "--ephemeral", "--skip-git-repo-check", "--ignore-user-config", "--ignore-rules", "--color", "never", "-C", SandboxCommand.Workspace };
        args.AddRange(tools ? ["--dangerously-bypass-approvals-and-sandbox"] : ["--sandbox", "read-only", "--disable", "shell_tool"]);
        foreach (var feature in DisabledFeatures)
        {
            args.AddRange(["--disable", feature]);
        }

        args.AddRange(["-c", "web_search=\"disabled\""]);
        if (model != null)
        {
            args.AddRange(["-m", model]);
        }

        args.Add("-");
        return new SandboxCommand(execUser, ["CODEX_API_KEY", "CODEX_HOME=" + Home], SandboxCommand.Workspace, args, Egress: true, Input: true);
    }

    /// <summary>
    /// --json の出力（JSON Lines）を読む。item.completed の agent_message の最後の text を答えにし、turn.completed の usage を足し合わせる。
    /// turn.failed と error があれば失敗にする。
    /// </summary>
    public static AgentRunResult ParseOutput(string standardOutput, double seconds, string? transcriptPath)
    {
        ArgumentNullException.ThrowIfNull(standardOutput);
        string? text = null;
        string? error = null;
        long? input = null;
        long? output = null;
        foreach (var line in standardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            JsonObject? e;
            try
            {
                e = JsonNode.Parse(line) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }

            if (e == null)
            {
                continue;
            }

            var item = e["item"] as JsonObject;
            var itemType = item?["type"]?.ToString();
            switch (e["type"]?.ToString())
            {
                case "item.completed" when itemType == "agent_message":
                    text = item?["text"]?.ToString();
                    break;
                case "turn.completed":
                    if (e["usage"] is JsonObject usage)
                    {
                        input = (input ?? 0) + (Number(usage["input_tokens"]) ?? 0);
                        output = (output ?? 0) + (Number(usage["output_tokens"]) ?? 0);
                    }

                    break;
                case "turn.failed":
                    error = e["error"]?["message"]?.ToString() ?? e["error"]?.ToJsonString() ?? "turn.failed";
                    break;
                case "error":
                    error = e["message"]?.ToString() ?? e.ToJsonString();
                    break;
            }
        }

        var cost = new TrialCost(null, seconds, input, output);
        if (error != null && text == null)
        {
            return new AgentRunResult(false, "Codex が失敗しました：" + error, null, null, cost, transcriptPath);
        }

        if (text == null)
        {
            return new AgentRunResult(false, "Codex の出力に答え（agent_message）がありません：" + AgentLaunchers.Tail(standardOutput), null, null, cost, transcriptPath);
        }

        return new AgentRunResult(true, null, text, AgentLaunchers.ExtractJson(text), cost, transcriptPath);
    }

    private static long? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
}
