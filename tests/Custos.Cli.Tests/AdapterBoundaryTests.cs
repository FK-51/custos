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
        // 適合テストは共通コアが組み立てる（共通コアの項目と、基盤の項目。アダプタは持たない）
        var suite = new Custos.Verification.Conformance.PlatformConformance(adapter.Platform);
        Assert.Equal(
            ["A-1", "A-2", "A-3", "A-4", "A-5", "B-1", "B-2", "B-3", "B-4", "B-5", "C-1", "C-2", "C-3", "C-4", "D-1", "D-2", "D-3", "D-4", "E-1", "E-2", "E-3", "E-4", "E-5", "F-1", "F-2", "F-3", "F-4"],
            suite.Items().Select(i => i.Info.Id));
        Assert.All(suite.BreakageExpectations.Keys, breakage => Assert.Contains(breakage, suite.Breakages));

        // わざと壊す確認の、壊し方と不合格になるべき項目の対応は、作り替えの前と同じ
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["config_missing_required"] = ["A-2"],
            ["state_nonexistent_column"] = ["A-3"],
            ["reset_skip_db_replace"] = ["B-1"],
            ["read_without_settle"] = ["B-2"],
            ["blank_screenshot"] = ["C-2"],
            ["bypass_proxy"] = ["C-4", "E-1"],
            ["external_egress"] = ["E-2"],
            ["sandbox_sees_verify_repo"] = ["E-3"],
            ["proxy_adds_header"] = ["E-4"],
            ["automation_user_agent"] = ["E-4"],
        };
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), suite.BreakageExpectations.Keys.Order(StringComparer.Ordinal));
        Assert.All(expected, pair => Assert.Equal(pair.Value, suite.BreakageExpectations[pair.Key]));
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
