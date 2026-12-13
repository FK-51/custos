using System.Text.Json.Nodes;
using Custos.Cli.Commands;
using Custos.Core.Results;
using Custos.Core.Util;

namespace Custos.Cli.Tests;

/// <summary>custos dashboard の読み取り：結果の保存先から、一覧、実行中のもの、読み解ける結果を作る。実行の外のファイルは読ませない。</summary>
public sealed class DashboardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "custos-dashboard-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _workspace;
    private readonly DashboardData _data;

    public DashboardTests()
    {
        foreach (var dir in new[] { "verify", "data", "app", "framework" })
        {
            Directory.CreateDirectory(Path.Combine(_root, dir));
        }

        _workspace = new Workspace(Path.Combine(_root, "verify"), Path.Combine(_root, "data"), Path.Combine(_root, "app"), Path.Combine(_root, "framework"));
        _data = new DashboardData(_workspace, () => throw new CustosException("設定がありません"));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AnEmptyResultsDirectoryShowsNothing()
    {
        var overview = _data.Overview();
        Assert.Equal(0, overview["total"]?.GetValue<int>());
        Assert.Empty(_data.Runs(null, 10));
        Assert.Equal("設定がありません", overview["app"]?["error"]?.GetValue<string>());
        Assert.False(_data.Registry()["exists"]?.GetValue<bool>());
    }

    [Fact]
    public void RunsAreListedWithTheirResults()
    {
        var store = new RunStore(_workspace.ResultsDir);
        var done = store.Begin("testapi", null, null, new Dictionary<string, string>(StringComparer.Ordinal) { ["url"] = "http://127.0.0.1:8099/" });
        done.WriteJson("testapi.json", new
        {
            overall = "failed",
            items = new[] { new { Id = "T-1", Title = "宣言", Status = "passed", Detail = "ok" }, new { Id = "T-6", Title = "本番", Status = "failed", Detail = "200" } },
        });
        done.WriteText("testapi.md", "# 自己検査\n");
        done.Seal("failed");
        var running = store.Begin("conformance", null, null);
        running.WriteText("progress.txt", "A-1\n");

        var overview = _data.Overview();
        Assert.Equal(2, overview["total"]?.GetValue<int>());
        Assert.Equal(done.Id, overview["testapi"]?["id"]?.GetValue<string>());
        Assert.Equal("failed", overview["testapi"]?["status"]?.GetValue<string>());
        Assert.Equal(running.Id, Assert.Single(overview["running"]?.AsArray() ?? [])?["id"]?.GetValue<string>());

        var runs = _data.Runs(null, 10);
        Assert.Equal([running.Id, done.Id], runs.Select(r => r?["id"]?.GetValue<string>()));
        Assert.Equal("failed 1・passed 1", runs[1]?["headline"]?.GetValue<string>());
        Assert.Single(_data.Runs("testapi", 10));

        var detail = _data.Run(done.Id) ?? throw new InvalidOperationException("実行が読めない");
        Assert.True(detail["sealed"]?.GetValue<bool>());
        Assert.Equal(2, detail["testapi"]?.AsArray().Count);
        Assert.Equal("# 自己検査\n", detail["markdown"]?.GetValue<string>());
        Assert.Equal("http://127.0.0.1:8099/", detail["labels"]?["url"]?.GetValue<string>());
        Assert.Contains(detail["files"]?.AsArray() ?? [], f => f?["path"]?.GetValue<string>() == "testapi.json");

        var file = _data.FileText(done.Id, "testapi.md") ?? throw new InvalidOperationException("ファイルが読めない");
        Assert.Equal("# 自己検査\n", file["text"]?.GetValue<string>());
        Assert.True(_data.VerifyChain()["ok"]?.GetValue<bool>());
    }

    [Fact]
    public void FilesOutsideARunCannotBeRead()
    {
        var store = new RunStore(_workspace.ResultsDir);
        var run = store.Begin("testapi", null, null);
        run.Seal("passed");
        File.WriteAllText(Path.Combine(_workspace.DataDir, "secret.txt"), "秘密");

        Assert.Null(_data.FileText(run.Id, "../../../secret.txt"));
        Assert.Null(_data.FileText("..", "secret.txt"));
        Assert.Null(_data.Run("../results"));
        Assert.Null(_data.Run("000999-none"));
    }

    [Fact]
    public void ARunningRunWithoutRecentWritesIsStale()
    {
        var store = new RunStore(_workspace.ResultsDir);
        var run = store.Begin("loop", null, null);
        foreach (var file in Directory.EnumerateFiles(run.Dir))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow - DashboardCommands.StaleAfter - TimeSpan.FromMinutes(1));
        }

        Assert.Equal("stale", _data.Runs(null, 10)[0]?["status"]?.GetValue<string>());
        Assert.Equal("stale", _data.Overview()["counts"]?.AsObject().Single().Key);
        Assert.IsType<JsonObject>(_data.Run(run.Id));
    }
}
