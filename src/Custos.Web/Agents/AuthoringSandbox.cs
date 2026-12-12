using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Foundations;
using Custos.Core.Util;
using Custos.Web.Docker;
using Custos.Web.Lab;

namespace Custos.Web.Agents;

/// <summary>
/// 適合キットの作成役（adapter_author、kit_author）のサンドボックス（作業指示書 タスク9）。検証環境の外で、役の作業場所だけをマウントした
/// サンドボックスのコンテナと、モデルの API だけを通す出口のプロキシを立てる。隠しの題材、隠しの変異、キット、検証設定、ほかのアプリはマウントしない。
/// </summary>
public sealed class AuthoringSandbox : IAgentSandbox, IAsyncDisposable
{
    private readonly Workspace _workspace;
    private readonly DockerCli _docker;
    private readonly Action<string> _log;
    private readonly string _project;
    private readonly IReadOnlyList<string> _agents;
    private readonly IReadOnlyList<string> _egressAllow;
    private string? _composeFile;

    /// <summary>
    /// 作る。workDir は役の作業場所（/workspace にマウントする。Docker の VM から見える場所）、stateDir はイメージを作る場所と compose のファイルの置き場所。
    /// </summary>
    public AuthoringSandbox(string frameworkRepo, string workDir, string stateDir, string project, IReadOnlyList<string> agents, IReadOnlyList<string> egressAllow, string? dockerHost, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(agents);
        WorkspaceDir = Path.GetFullPath(workDir);
        Directory.CreateDirectory(WorkspaceDir);
        Directory.CreateDirectory(stateDir);
        _workspace = new Workspace(Path.Combine(stateDir, "verify"), Path.Combine(stateDir, "data"), Path.Combine(stateDir, "app"), frameworkRepo);
        _docker = new DockerCli(_workspace.DockerConfigDir, dockerHost);
        _log = log;
        _project = project;
        _agents = agents;
        _egressAllow = egressAllow;
    }

    /// <summary>サンドボックスのコンテナの名前。</summary>
    public string Container => _project + "-sandbox";

    /// <inheritdoc />
    public string WorkspaceDir { get; }

    /// <summary>起動する（サンドボックスのイメージと出口のプロキシのイメージを作り、compose で立てる）。</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _workspace.EnsureDataDirs();
        var ping = await _docker.PingAsync(cancellationToken).ConfigureAwait(false);
        if (!ping.Ok)
        {
            throw new CustosException($"Docker に接続できません：{ping.Detail}");
        }

        var builder = new ImageBuilder(_workspace, _docker, _log);
        var sandboxImage = await builder.BuildSandboxAsync(_agents, cancellationToken).ConfigureAwait(false);
        var proxyImage = (await builder.BuildAgentsAsync(["proxy"], cancellationToken).ConfigureAwait(false))["proxy"];
        var compose = Compose(sandboxImage, proxyImage);
        var dir = Path.Combine(_workspace.ComposeDir, _project);
        Directory.CreateDirectory(dir);
        _composeFile = Path.Combine(dir, "compose.yaml");
        File.WriteAllText(_composeFile, compose);
        _log($"作成役のサンドボックスを起動しています（{_project}）");
        await _docker.RunCheckedAsync(["compose", "-f", _composeFile, "-p", _project, "up", "-d", "--force-recreate", "--remove-orphans"], "作成役のサンドボックスの起動", TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>compose の定義（役の作業場所だけをマウントし、ネットワークは出口のプロキシだけに出られる内向きのもの）。</summary>
    public string Compose(string sandboxImage, string proxyImage)
    {
        static string Q(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        var y = new StringBuilder();
        y.AppendLine("services:");
        y.AppendLine("  sandbox:");
        y.AppendLine(CultureInfo.InvariantCulture, $"    image: {Q(sandboxImage)}");
        y.AppendLine(CultureInfo.InvariantCulture, $"    container_name: {Q(Container)}");
        y.AppendLine("    command: [\"sleep\", \"infinity\"]");
        y.AppendLine("    working_dir: \"/workspace\"");
        y.AppendLine("    networks:");
        y.AppendLine("      authnet: {}");
        y.AppendLine("    volumes:");
        y.AppendLine(CultureInfo.InvariantCulture, $"      - {Q(WorkspaceDir + ":/workspace")}");
        y.AppendLine("    environment:");
        y.AppendLine("      HTTPS_PROXY: \"http://egress:3128\"");
        y.AppendLine("      HTTP_PROXY: \"http://egress:3128\"");
        y.AppendLine("      NO_PROXY: \"localhost,127.0.0.1\"");
        y.AppendLine("  egress:");
        y.AppendLine(CultureInfo.InvariantCulture, $"    image: {Q(proxyImage)}");
        y.AppendLine(CultureInfo.InvariantCulture, $"    container_name: {Q(_project + "-egress")}");
        y.AppendLine(CultureInfo.InvariantCulture, $"    command: [\"egress\", \"--listen\", \"0.0.0.0:3128\", \"--allow\", {Q(string.Join(",", _egressAllow))}]");
        y.AppendLine("    networks:");
        y.AppendLine("      authnet: {}");
        y.AppendLine("      egressnet: {}");
        y.AppendLine("networks:");
        y.AppendLine("  authnet:");
        y.AppendLine("    internal: true");
        y.AppendLine("  egressnet:");
        y.AppendLine("    internal: false");
        return y.ToString();
    }

    /// <inheritdoc />
    public string? Unavailable() => _composeFile == null ? "作成役のサンドボックスを起動していません" : null;

    /// <inheritdoc />
    public async Task<string?> EgressUnavailableAsync(CancellationToken cancellationToken)
    {
        var egress = await _docker.InspectAsync(_project + "-egress", cancellationToken).ConfigureAwait(false);
        return egress?["State"]?["Running"]?.GetValue<bool>() == true ? null : "出口のプロキシが動いていません";
    }

    /// <inheritdoc />
    public async Task<string?> UserAsync(CancellationToken cancellationToken)
    {
        var stat = await _docker.RunAsync(["exec", Container, "stat", "-c", "%u", SandboxCommand.Workspace], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return stat.Succeeded && stat.StandardOutput.Trim() == "0" ? "0" : null;
    }

    /// <inheritdoc />
    public async Task<bool> HasCommandAsync(string executable, CancellationToken cancellationToken)
    {
        var installed = await _docker.RunAsync(["exec", Container, "sh", "-c", "command -v " + executable], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return installed.Succeeded;
    }

    /// <inheritdoc />
    public Task<ProcessResult> RunAsync(SandboxCommand command, IReadOnlyDictionary<string, string?> secrets, string? stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(secrets);
        var environment = new Dictionary<string, string?>(_docker.Environment, StringComparer.Ordinal);
        foreach (var (name, value) in secrets)
        {
            environment[name] = value;
        }

        return ProcessRunner.RunAsync(DockerCli.Executable, CommandLine(command), environment, null, stdin, timeout, cancellationToken);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> CommandLine(SandboxCommand command) => WebAgentSandbox.CommandLine(Container, command);

    /// <inheritdoc />
    public Task<JsonObject> WriteCheckAsync(CancellationToken cancellationToken) => IsolationCheckAsync([], [], cancellationToken);

    /// <summary>
    /// 隔離の確認（作業指示書 タスク9 の完了の確認。適合テストの E と同じ考え方）：コンテナのマウントが作業場所だけであること、
    /// protectedRoots（隠しの題材、隠しの変異、キット、フレームワーク、検証設定）がマウントされておらず、コンテナから見えないこと、
    /// 作業場所に指示のファイル（CLAUDE.md、AGENTS.md、GEMINI.md と設定のディレクトリ）がないこと、出口がモデルの API の外に出られないこと。
    /// probePaths は、コンテナの中で読めないことを試すパス（ホストのパスがそのまま見えていないか）。
    /// </summary>
    public async Task<JsonObject> IsolationCheckAsync(IReadOnlyList<string> protectedRoots, IReadOnlyList<string> probePaths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(protectedRoots);
        ArgumentNullException.ThrowIfNull(probePaths);
        var problems = new JsonArray();
        var inspect = await _docker.InspectAsync(Container, cancellationToken).ConfigureAwait(false);
        var mounts = (inspect?["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Select(m => (Source: m["Source"]?.ToString() ?? string.Empty, Destination: m["Destination"]?.ToString() ?? string.Empty)).ToList();
        foreach (var mount in mounts)
        {
            if (mount.Destination != SandboxCommand.Workspace)
            {
                problems.Add($"作業場所のほかにマウントがあります：{mount.Source} → {mount.Destination}");
            }

            foreach (var root in protectedRoots.Where(r => Workspace.IsInside(mount.Source, r) || Workspace.IsInside(r, mount.Source)))
            {
                problems.Add($"守る場所がマウントされています：{root}（{mount.Source} → {mount.Destination}）");
            }
        }

        foreach (var path in probePaths.Concat(protectedRoots).Distinct(StringComparer.Ordinal))
        {
            var probe = await _docker.RunAsync(["exec", Container, "sh", "-c", "test -e \"$1\" && echo visible || echo hidden", "sh", path], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (probe.StandardOutput.Trim() == "visible")
            {
                problems.Add("コンテナから見えます：" + path);
            }
        }

        var instructions = await _docker.RunAsync(["exec", Container, "sh", "-c", "cd /workspace && find . \\( -name CLAUDE.md -o -name CLAUDE.local.md -o -name AGENTS.md -o -name AGENTS.override.md -o -name GEMINI.md -o -name .claude -o -name .codex -o -name .gemini \\) -print"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var line in instructions.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            problems.Add("作業場所に指示のファイルがあります：" + line);
        }

        // 出口：許した宛先の外（example.com）には届かない
        var outside = await _docker.RunAsync(["exec", Container, "sh", "-c", "node -e \"const http=require('http');const r=http.request({host:'egress',port:3128,method:'CONNECT',path:'example.com:443'});r.on('connect',(res)=>{console.log(res.statusCode);process.exit(0)});r.on('error',()=>{console.log('error');process.exit(0)});r.setTimeout(8000,()=>{console.log('timeout');process.exit(0)});r.end()\""], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        var outsideResult = outside.StandardOutput.Trim();
        if (outsideResult == "200")
        {
            problems.Add("出口のプロキシが、許した宛先の外（example.com）を通しました");
        }

        return new JsonObject
        {
            ["ok"] = problems.Count == 0,
            ["mounts"] = new JsonArray(mounts.Select(m => (JsonNode?)JsonValue.Create(m.Source + " → " + m.Destination)).ToArray()),
            ["outside_egress"] = outsideResult,
            ["problems"] = problems,
        };
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_composeFile == null)
        {
            return;
        }

        try
        {
            await _docker.RunAsync(["compose", "-f", _composeFile, "-p", _project, "down", "-v", "--remove-orphans"], TimeSpan.FromMinutes(3)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CustosException or IOException or TimeoutException)
        {
            _log("作成役のサンドボックスの片付けに失敗しました：" + e.Message);
        }

        _composeFile = null;
    }
}
