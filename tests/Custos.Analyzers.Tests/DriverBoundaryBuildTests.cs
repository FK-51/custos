using System.Diagnostics;

namespace Custos.Analyzers.Tests;

/// <summary>
/// 違反するコードで、ビルドが本当に失敗すること（アダプタ適合キットの作業指示書 タスク2の完了の確認）。
/// Fixtures/ の見本を dotnet build する（リポジトリの Directory.Build.props と解析器がそのまま効く）。
/// </summary>
public sealed class DriverBoundaryBuildTests
{
    [Fact]
    public async Task ADriverNamedProjectThatCreatesFindingsFailsToBuild()
    {
        var (code, output) = await BuildAsync(Path.Combine("Fixtures", "ViolatingDriver", "Custos.Drivers.Violating.csproj"));
        Assert.NotEqual(0, code);
        Assert.Contains("CUS010", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AProjectUnderDriversThatReadsConfigFailsToBuild()
    {
        var (code, output) = await BuildAsync(Path.Combine("Fixtures", "drivers", "PathDriver", "PathDriver.csproj"));
        Assert.NotEqual(0, code);
        Assert.Contains("CUS010", output, StringComparison.Ordinal);
    }

    private static async Task<(int Code, string Output)> BuildAsync(string relative)
    {
        var project = Path.Combine(TestsDirectory(), relative);
        Assert.True(File.Exists(project), project);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "build", project, "-nologo", "-v", "q", "-p:RestoreLockedMode=false" })
        {
            start.ArgumentList.Add(argument);
        }

        // VS Code の C# 拡張が渡す MSBuild の設定は、リポジトリの外のビルドを壊すことがあるので外す
        start.Environment.Remove("CustomAfterMicrosoftCommonTargets");
        start.Environment.Remove("CustomAfterMicrosoftCommonCrossTargetingTargets");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet を起動できません");
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>このテストのプロジェクトの場所（Custos.slnx の tests/Custos.Analyzers.Tests）。</summary>
    private static string TestsDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Custos.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "tests", "Custos.Analyzers.Tests");
    }
}
