using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Core.Tests;

/// <summary>
/// 役ごとのエージェントの決め方（設計書 第18.9節）。知らないエージェントは誤りにし（黙って代役で動かさない）、
/// 探索役と修正役などは別々に決められる。agents.yaml の制約（differ）と、出口のプロキシの宛先の確認。
/// </summary>
public sealed class AgentSelectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-agents-" + Guid.NewGuid().ToString("N"));

    public AgentSelectionTests()
    {
        // 参照アプリの設定（フレームワークのリポジトリにある。agents.yaml はない）を写す
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Custos.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        Directory.CreateDirectory(_dir);
        foreach (var file in Directory.GetFiles(Path.Combine(directory.FullName, "reference-app", "verify", "config")))
        {
            File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly AgentsConfig Config = new(
        "claude-code",
        null,
        new Dictionary<string, RoleAssignment>
        {
            ["explorer"] = new("explorer", "claude-code", "claude-sonnet-5-5"),
            ["fixer"] = new("fixer", "codex", "gpt-6-codex"),
            ["verifier"] = new("verifier", "gemini-cli", "gemini-3-pro"),
        },
        [],
        "warn",
        null);

    [Fact]
    public void NothingSpecifiedMeansTheScriptedStandIn()
    {
        var agent = AgentSelection.Resolve(Config, "explorer", null);
        Assert.True(agent.IsScripted);
        Assert.Equal("scripted", agent.Label);
        Assert.True(AgentSelection.Resolve(Config, "fixer", "scripted").IsScripted);
    }

    [Fact]
    public void UnknownAgentsAreAnErrorNotTheStandIn()
    {
        var error = Assert.Throws<CustosException>(() => AgentSelection.Resolve(Config, "explorer", "claude", "--explorer-agent"));
        Assert.Contains("--explorer-agent に対応していないエージェントが指定されました：claude", error.Message, StringComparison.Ordinal);
        Assert.Contains("claude-code", error.Message, StringComparison.Ordinal);
        Assert.Throws<CustosException>(() => AgentSelection.Resolve(null, "fixer", "codexx"));
    }

    [Fact]
    public void ConfigUsesTheAssignmentOfEachRole()
    {
        Assert.Equal(new RoleAgent("explorer", "claude-code", "claude-sonnet-5-5"), AgentSelection.Resolve(Config, "explorer", "config"));
        Assert.Equal(new RoleAgent("fixer", "codex", "gpt-6-codex"), AgentSelection.Resolve(Config, "fixer", "config"));

        // 役が書いてなければ defaults、agents.yaml がなければ claude-code
        Assert.Equal(new RoleAgent("attacker", "claude-code", null), AgentSelection.Resolve(Config, "attacker", "config"));
        Assert.Equal(new RoleAgent("arbiter", "claude-code", null), AgentSelection.Configured(null, "arbiter"));
    }

    [Fact]
    public void TheConfiguredModelIsUsedOnlyWithTheSameAgent()
    {
        // 同じエージェントなら agents.yaml のモデル。違うエージェントには、別のエージェントのモデル名を渡さない（既定のモデル）
        Assert.Equal("claude-sonnet-5-5", AgentSelection.Resolve(Config, "explorer", "claude-code").Model);
        Assert.Null(AgentSelection.Resolve(Config, "explorer", "codex").Model);
        Assert.Equal("gpt-6-codex", AgentSelection.Resolve(Config, "fixer", "codex").Model);
        Assert.Equal("codex:gpt-6-codex", AgentSelection.Resolve(Config, "fixer", "codex").Label);
    }

    [Fact]
    public void TheSandboxGetsTheConfiguredAgents()
    {
        Assert.Equal(["claude-code", "codex", "gemini-cli"], AgentSelection.ConfiguredAgents(Config));
        Assert.Equal(["claude-code"], AgentSelection.ConfiguredAgents(null));
        Assert.Equal("api.openai.com:443", AgentNames.ApiHost("codex"));
        Assert.Null(AgentNames.ApiHost("scripted"));
    }

    [Fact]
    public void UnknownAgentsInAgentsYamlAreFormatErrors()
    {
        File.WriteAllText(Path.Combine(_dir, "agents.yaml"), "version: 1\nroles:\n  explorer: { agent: claude, model: m }\n");
        var loaded = ConfigLoader.Load(_dir);
        Assert.False(loaded.Ok);
        Assert.Contains(loaded.FormatErrors, e => e.ToString().Contains("claude-code / codex / gemini-cli", StringComparison.Ordinal));
    }

    [Fact]
    public void DifferAndEgressAreChecked()
    {
        File.WriteAllText(Path.Combine(_dir, "agents.yaml"), """
            version: 1
            roles:
              explorer: { agent: codex, model: gpt-6 }
              verifier: { agent: codex, model: gpt-6 }
              seed_author: { agent: claude-code, model: claude-opus-5-5 }
            constraints:
              - differ: [explorer, verifier]
              - differ: [explorer, seed_author]
            """);
        var warned = ConfigLoader.Load(_dir);
        Assert.True(warned.Ok);
        Assert.Contains(warned.Warnings, w => w.Contains("differ に反しています：explorer と verifier が同じエージェントとモデル（codex:gpt-6）", StringComparison.Ordinal));
        Assert.DoesNotContain(warned.Warnings, w => w.Contains("explorer と seed_author", StringComparison.Ordinal));

        // 参照アプリの egress_allow は空：使うエージェントの API の宛先がない
        Assert.Contains(warned.Warnings, w => w.Contains("api.openai.com:443", StringComparison.Ordinal));
        Assert.Contains(warned.Warnings, w => w.Contains("api.anthropic.com:443", StringComparison.Ordinal));

        File.AppendAllText(Path.Combine(_dir, "agents.yaml"), "\non_violation: error\n");
        var refused = ConfigLoader.Load(_dir);
        Assert.False(refused.Ok);
        Assert.Contains(refused.ReferenceErrors, e => e.ToString().Contains("differ に反しています", StringComparison.Ordinal));
    }
}
