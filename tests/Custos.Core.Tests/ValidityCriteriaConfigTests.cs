using Custos.Core.Config;

namespace Custos.Core.Tests;

/// <summary>計測を無効とする基準の設定（environment.yaml の validity）。F-4 のばらつきを見るパーセンタイル。</summary>
public sealed class ValidityCriteriaConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-validity-" + Guid.NewGuid().ToString("N"));

    public ValidityCriteriaConfigTests()
    {
        // 参照アプリの設定（フレームワークのリポジトリにある）を写し、environment.yaml のプロファイルだけを差し替える
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Custos.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var source = Path.Combine(directory.FullName, "reference-app", "verify", "config");
        Directory.CreateDirectory(_dir);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ConfigLoadResult Load(string validity)
    {
        var path = Path.Combine(_dir, "environment.yaml");
        var text = File.ReadAllText(path).Replace(
            "resource_profiles: {}",
            "resource_profiles:\n  mini-1:\n    target: local\n    validity:\n" + validity,
            StringComparison.Ordinal);
        File.WriteAllText(path, text);
        return ConfigLoader.Load(_dir);
    }

    [Fact]
    public void VariancePercentileDefaultsTo99()
    {
        var loaded = Load("      max_cv: 10%\n");
        Assert.NotNull(loaded.Config);
        Assert.Equal(0.99, loaded.Config.Environment.ResourceProfiles["mini-1"].Validity.VariancePercentile);
    }

    [Fact]
    public void VariancePercentileCanBeSet()
    {
        var loaded = Load("      max_cv: 10%\n      variance_percentile: 95%\n");
        Assert.NotNull(loaded.Config);
        var validity = loaded.Config.Environment.ResourceProfiles["mini-1"].Validity;
        Assert.Equal(0.95, validity.VariancePercentile, 6);
        Assert.Equal(0.10, validity.MaxCv, 6);
    }

    [Fact]
    public void ZeroVariancePercentileIsRejected()
    {
        var loaded = Load("      variance_percentile: 0%\n");
        Assert.False(loaded.Ok);
        Assert.Contains(loaded.FormatErrors, e => e.Message.Contains("variance_percentile", StringComparison.Ordinal));
    }
}
