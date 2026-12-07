using Custos.Core.Agents;
using Custos.Core.Util;

namespace Custos.Cli;

/// <summary>コマンドの --agent（と役ごとの --explorer-agent など）から、役のエージェントを決める（設計書 第18.9節）。</summary>
public static class AgentArgs
{
    /// <summary>
    /// 役のエージェントを決める。roleOption（例 explorer-agent）があればそれを、なければ --agent を使う。どちらもなければ代役（scripted）。
    /// 知らない名前は誤り。AI のエージェントなら、起動できるか（認証の手段、サンドボックス）も確かめ、できなければ止める。
    /// </summary>
    public static RoleAgent Resolve(CliContext context, CliArgs args, string role, string? roleOption = null)
    {
        var agent = Name(context, args, role, roleOption);
        EnsureAvailable(context, agent);
        return agent;
    }

    /// <summary>名前だけを決める（起動できるかは確かめない）。役が複数あるコマンドは、先にすべての名前を確かめる。</summary>
    public static RoleAgent Name(CliContext context, CliArgs args, string role, string? roleOption = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var specific = roleOption == null ? null : args.Get(roleOption);
        return AgentSelection.Resolve(context.Config.Agents, role, specific ?? args.Get("agent"), specific != null ? "--" + roleOption : "--agent");
    }

    /// <summary>AI のエージェントなら、起動できるか（認証の手段、サンドボックス）を確かめ、できなければ止める。</summary>
    public static void EnsureAvailable(CliContext context, RoleAgent agent)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(agent);
        if (!agent.IsScripted && context.Agents.AgentUnavailable(agent.Agent) is { } reason)
        {
            throw new CustosException($"{agent.Role} のエージェント {agent.Agent} を起動できません：{reason}");
        }
    }
}
