using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Cli.Tests;

/// <summary>
/// コマンドとプラットフォームアダプタの境目（docs/architecture.md の 3.1）。コマンドは契約（IPlatformAdapter）だけを使い、
/// アダプタの実装を参照するのは AdapterCatalog だけ。アダプタは app.yaml の adapter で選ぶ。
/// </summary>
public sealed class AdapterBoundaryTests
{
    [Fact]
    public void CommandsUseOnlyTheAdapterContract()
    {
        var cli = Path.Combine(RepositoryRoot().FullName, "src", "Custos.Cli");
        var offenders = Directory.EnumerateFiles(cli, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(cli, f))
            .Where(f => !f.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !f.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => f != "AdapterCatalog.cs")
            .Where(f => File.ReadAllText(Path.Combine(cli, f)).Contains("Custos.Web.", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public async Task CatalogCreatesTheAdapterNamedInAppYaml()
    {
        var (workspace, config) = ReferenceApp();
        Assert.Equal("web-socketio", config.App.Adapter);

        // 作るだけでは検証環境（Docker）に触らない
        await using var adapter = AdapterCatalog.Create(config.App.Adapter, workspace, config, null, _ => { });
        Assert.Equal("web-socketio", adapter.Name);
        Assert.NotNull(adapter.Judging);
        Assert.NotNull(adapter.Reproduction);
        Assert.NotNull(adapter.Agents);
        Assert.NotNull(adapter.Calibration);
        Assert.NotNull(adapter.Performance);
        Assert.NotEmpty(adapter.Conformance.Items());
        Assert.All(adapter.Conformance.BreakageExpectations.Keys, breakage => Assert.Contains(breakage, adapter.Conformance.Breakages));
        Assert.Equal(["client", "attacker", "browser", "ops"], adapter.Environment.Components);
    }

    [Fact]
    public void CatalogRejectsUnknownAdapter()
    {
        var (workspace, config) = ReferenceApp();
        var error = Assert.Throws<CustosException>(() => AdapterCatalog.Create("unity", workspace, config, null, _ => { }));
        Assert.Contains("知らないアダプタです：unity", error.Message, StringComparison.Ordinal);
        Assert.Contains("web-socketio", error.Message, StringComparison.Ordinal);
    }

    /// <summary>参照アプリの設定（フレームワークのリポジトリにある）と、存在しない場所を指す Workspace。</summary>
    private static (Workspace Workspace, ConfigSet Config) ReferenceApp()
    {
        var root = RepositoryRoot().FullName;
        var loaded = ConfigLoader.Load(Path.Combine(root, "reference-app", "verify", "config"));
        Assert.NotNull(loaded.Config);
        var scratch = Path.Combine(Path.GetTempPath(), "custos-cli-tests-" + Guid.NewGuid().ToString("N"));
        return (new Workspace(Path.Combine(scratch, "verify"), Path.Combine(scratch, "data"), Path.Combine(scratch, "app"), root), loaded.Config);
    }

    private static DirectoryInfo RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Custos.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory;
    }
}
