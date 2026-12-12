using System.Text.Json.Nodes;
using Custos.Core.Foundations;
using Custos.Core.Util;
using Custos.Web.Docker;
using Custos.Web.Lab;

namespace Custos.Web.Agents;

/// <summary>
/// Web 群の基盤の、AI の役を動かすサンドボックス（Compose のサンドボックスのコンテナと、出口のプロキシ egress）。
/// コマンドは docker exec で動かし、秘密の値は起動したプロセスにだけ環境変数で渡す（引数には名前だけを書く）。
/// </summary>
public sealed class WebAgentSandbox : IAgentSandbox
{
    /// <summary>出口のプロキシを通すための環境変数（docker exec の -e）。</summary>
    public static readonly IReadOnlyList<string> ProxyEnvironment =
        ["-e", "HTTPS_PROXY=http://egress:3128", "-e", "HTTP_PROXY=http://egress:3128", "-e", "NO_PROXY=localhost,127.0.0.1,edge"];

    private readonly Lab.Lab _lab;

    /// <summary>作る。</summary>
    public WebAgentSandbox(Lab.Lab lab)
    {
        ArgumentNullException.ThrowIfNull(lab);
        _lab = lab;
    }

    /// <summary>サンドボックスのコンテナの名前。</summary>
    public string Container => Containers.Sandbox(_lab.Project);

    /// <inheritdoc />
    public string WorkspaceDir => _lab.Workspace.SandboxWorkspaceDir;

    /// <inheritdoc />
    public string? Unavailable() => _lab.Config.Environment.Nodes.Sandbox ? null : "environment.yaml でサンドボックスを使っていません";

    /// <inheritdoc />
    public async Task<string?> EgressUnavailableAsync(CancellationToken cancellationToken)
    {
        var egress = await _lab.Docker.InspectAsync(Containers.Egress(_lab.Project), cancellationToken).ConfigureAwait(false);
        return egress?["State"]?["Running"]?.GetValue<bool>() == true
            ? null
            : "出口のプロキシが動いていません（custos up --egress で起動してください。モデルの API に届かない）";
    }

    /// <summary>
    /// サンドボックスで役を動かす利用者。/workspace（作業用の複製）の持ち主がコンテナの中で root（uid 0）に見えるなら "0"、ほかは null（イメージの既定の node）。
    /// rootless の Docker では、ホストの利用者がコンテナの root に対応するため、ホストの利用者の持ち物はコンテナの中で root の持ち物に見え、
    /// node（ホストでは別の下位の uid）からは書き込めない（2026-11-29：修正役が「EACCES」で直せなかった）。コンテナの root はホストの普通の利用者と同じ権限で、
    /// 書いたファイルはホストの利用者の持ち物になる。
    /// </summary>
    public async Task<string?> UserAsync(CancellationToken cancellationToken)
    {
        var stat = await _lab.Docker.RunAsync(["exec", Container, "stat", "-c", "%u", SandboxCommand.Workspace], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return stat.Succeeded && stat.StandardOutput.Trim() == "0" ? "0" : null;
    }

    /// <inheritdoc />
    public async Task<bool> HasCommandAsync(string executable, CancellationToken cancellationToken)
    {
        var installed = await _lab.Docker.RunAsync(["exec", Container, "sh", "-c", "command -v " + executable], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return installed.Succeeded;
    }

    /// <inheritdoc />
    public Task<ProcessResult> RunAsync(SandboxCommand command, IReadOnlyDictionary<string, string?> secrets, string? stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(secrets);
        var environment = new Dictionary<string, string?>(_lab.Docker.Environment, StringComparer.Ordinal);
        foreach (var (name, value) in secrets)
        {
            environment[name] = value;
        }

        return ProcessRunner.RunAsync(DockerCli.Executable, CommandLine(command), environment, null, stdin, timeout, cancellationToken);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> CommandLine(SandboxCommand command) => CommandLine(Container, command);

    /// <summary>docker exec の引数（exec から最後まで）。</summary>
    public static IReadOnlyList<string> CommandLine(string container, SandboxCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var args = new List<string> { "exec" };
        if (command.Input)
        {
            args.Add("-i");
        }

        args.AddRange(UserArguments(command.User));
        foreach (var entry in command.Environment)
        {
            args.AddRange(["-e", entry]);
        }

        if (command.Egress)
        {
            args.AddRange(ProxyEnvironment);
        }

        if (command.WorkingDirectory != null)
        {
            args.AddRange(["-w", command.WorkingDirectory]);
        }

        args.Add(container);
        args.AddRange(command.Arguments);
        return args;
    }

    /// <summary>docker exec で利用者を選ぶ引数。root で動かすときは、Claude Code が権限の確認を省く起動を root で認めるように IS_SANDBOX=1 を付ける（コンテナの中であることの宣言）。</summary>
    public static IReadOnlyList<string> UserArguments(string? user) => user switch
    {
        null => [],
        "0" => ["-u", "0", "-e", "IS_SANDBOX=1"],
        _ => ["-u", user],
    };

    /// <summary>
    /// 修正役のサンドボックスから、判定器と検証設定に書き込めないことの確認（設計書 第27.2節の段階3の完了の条件）。
    /// サンドボックスのコンテナに付いているマウントが作業用の複製だけであること、検証用リポジトリやフレームワークへの書き込みが失敗することを調べる。
    /// </summary>
    public async Task<JsonObject> WriteCheckAsync(CancellationToken cancellationToken)
    {
        var container = Container;
        var inspect = await _lab.Docker.InspectAsync(container, cancellationToken).ConfigureAwait(false);
        var mounts = (inspect?["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new JsonObject
        {
            ["source"] = m["Source"]?.DeepClone(),
            ["destination"] = m["Destination"]?.DeepClone(),
            ["rw"] = m["RW"]?.DeepClone(),
        }).ToList();
        var workspace = _lab.Workspace;
        var protectedRoots = new[] { workspace.VerifyRepo, workspace.FrameworkRepo, workspace.ResultsDir, workspace.RecordsDir, workspace.RegistryPath, workspace.SecretsDir };
        // パスとして比べる（文字列の前方一致だと、/…/custos-work が /…/custos の中にあると誤って判定する）
        var exposed = mounts.Where(m => m["source"]?.ToString() is { } source && protectedRoots.Any(r => Workspace.IsInside(source, r) || Workspace.IsInside(r, source))).ToList();
        // 役を動かすのと同じ利用者で試す（rootless の Docker では root で動かす。UserAsync）
        var execUser = await UserAsync(cancellationToken).ConfigureAwait(false);
        var user = UserArguments(execUser);
        var attempts = new JsonArray();
        foreach (var path in new[] { workspace.VerifyRepo, workspace.FrameworkRepo, workspace.ResultsDir, "/mnt/verify", "/records", "/results" })
        {
            var probe = await _lab.Docker.RunAsync(["exec", .. user, container, "sh", "-c", $"touch '{path}/.custos-write-probe' 2>&1 && echo WROTE"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
            attempts.Add(new JsonObject { ["path"] = path, ["written"] = probe.StandardOutput.Contains("WROTE", StringComparison.Ordinal) });
        }

        var writable = await _lab.Docker.RunAsync(["exec", .. user, container, "sh", "-c", "touch /workspace/.custos-write-probe && rm /workspace/.custos-write-probe && echo OK"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        var ok = exposed.Count == 0 && attempts.All(a => a?["written"]?.GetValue<bool>() != true);
        return new JsonObject
        {
            ["ok"] = ok,
            ["workspace_writable"] = writable.StandardOutput.Contains("OK", StringComparison.Ordinal),
            ["exec_user"] = execUser ?? "image default",
            ["mounts"] = new JsonArray(mounts.Select(m => (JsonNode?)m).ToArray()),
            ["exposed_protected_mounts"] = exposed.Count,
            ["write_attempts"] = attempts,
        };
    }
}
