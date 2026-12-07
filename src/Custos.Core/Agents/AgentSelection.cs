using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Core.Agents;

/// <summary>
/// エージェントの名前（agents.yaml の agent、コマンドの --agent）。設計書 第18.9節。
/// 起動できるのは、ここに挙げたものだけ。知らない名前は設定の検査とコマンドで誤りにする（黙って代役で動かさない）。
/// </summary>
public static class AgentNames
{
    /// <summary>決定的な代役（AI を使わない）。コマンドの --agent だけで使う。</summary>
    public const string Scripted = "scripted";

    /// <summary>Claude Code。</summary>
    public const string ClaudeCode = "claude-code";

    /// <summary>OpenAI の Codex CLI。</summary>
    public const string Codex = "codex";

    /// <summary>Google の Gemini CLI。</summary>
    public const string GeminiCli = "gemini-cli";

    /// <summary>コマンドの --agent だけで使う：役ごとに agents.yaml の割り当てを使う。</summary>
    public const string Config = "config";

    /// <summary>起動できる AI のエージェント（agents.yaml に書けるもの）。</summary>
    public static readonly IReadOnlyList<string> Ai = [ClaudeCode, Codex, GeminiCli];

    /// <summary>コマンドの --agent に書けるもの。</summary>
    public static readonly IReadOnlyList<string> CommandChoices = [Scripted, ClaudeCode, Codex, GeminiCli, Config];

    /// <summary>AI のエージェントか。</summary>
    public static bool IsAi(string name) => Ai.Contains(name, StringComparer.Ordinal);

    /// <summary>
    /// モデルの API の宛先（出口のプロキシで許可する host:port）。environment.yaml の egress_allow に要る。
    /// Codex は API キーで使う（ChatGPT のログインは使わない）。
    /// </summary>
    public static string? ApiHost(string name) => name switch
    {
        ClaudeCode => "api.anthropic.com:443",
        Codex => "api.openai.com:443",
        GeminiCli => "generativelanguage.googleapis.com:443",
        _ => null,
    };
}

/// <summary>役に割り当てたエージェントとモデル。Model が null ならエージェントの既定のモデル。</summary>
public sealed record RoleAgent(string Role, string Agent, string? Model)
{
    /// <summary>代役（AI を使わない）か。</summary>
    public bool IsScripted => Agent == AgentNames.Scripted;

    /// <summary>記録に書く名前（エージェント:モデル。代役は scripted）。</summary>
    public string Label => IsScripted ? Agent : $"{Agent}:{Model ?? "default"}";

    /// <summary>代役。</summary>
    public static RoleAgent Scripted(string role) => new(role, AgentNames.Scripted, null);
}

/// <summary>役ごとのエージェントの決め方（設計書 第18.9節）。</summary>
public static class AgentSelection
{
    /// <summary>
    /// agents.yaml の割り当て。役が書いてなければ defaults、agents.yaml がなければ claude-code（既定のモデル）。
    /// </summary>
    public static RoleAgent Configured(AgentsConfig? config, string role) =>
        config?.Roles.GetValueOrDefault(role) is { } assigned
            ? new RoleAgent(role, assigned.Agent, assigned.Model)
            : new RoleAgent(role, config?.DefaultAgent ?? AgentNames.ClaudeCode, config?.DefaultModel);

    /// <summary>
    /// コマンドの指定から、役のエージェントを決める。
    /// - 指定なし：代役（scripted）。AI を動かすのは、明示したときだけ（費用がかかるため）。
    /// - config：agents.yaml の割り当て。
    /// - エージェントの名前：そのエージェント。モデルは、agents.yaml でその役に同じエージェントを割り当てていればそのモデル、
    ///   違うエージェントならエージェントの既定（別のエージェントのモデル名を渡さない）。
    /// - 知らない名前：誤り（option は誤りの説明に使う、--agent など）。
    /// </summary>
    public static RoleAgent Resolve(AgentsConfig? config, string role, string? specified, string option = "--agent")
    {
        if (specified == null || specified == AgentNames.Scripted)
        {
            return RoleAgent.Scripted(role);
        }

        if (specified == AgentNames.Config)
        {
            return Configured(config, role);
        }

        if (!AgentNames.IsAi(specified))
        {
            throw new CustosException($"{option} に対応していないエージェントが指定されました：{specified}（使えるもの：{string.Join("、", AgentNames.CommandChoices)}）");
        }

        var configured = Configured(config, role);
        return new RoleAgent(role, specified, configured.Agent == specified ? configured.Model : null);
    }

    /// <summary>agents.yaml で役に割り当てている AI のエージェント（サンドボックスのイメージに入れるもの）。名前の順。</summary>
    public static IReadOnlyList<string> ConfiguredAgents(AgentsConfig? config)
    {
        if (config == null)
        {
            return [AgentNames.ClaudeCode];
        }

        return config.Roles.Values.Select(r => r.Agent).Append(config.DefaultAgent)
            .Where(AgentNames.IsAi).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }
}
