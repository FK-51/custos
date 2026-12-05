using System.Text.Json.Nodes;
using Custos.Core.Calibration;
using Custos.Web.SocketIO.Calibration;

namespace Custos.Web.SocketIO.Tests;

/// <summary>カナリアの直近の実行の検出率（設計書 第19.7節）。カナリアの表示・成熟度・リリース判定で同じ数え方をする。</summary>
public sealed class CanaryRateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-canary-" + Guid.NewGuid().ToString("N"));

    public CanaryRateTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string History(params string[] lines)
    {
        var path = Path.Combine(_dir, "canaries.jsonl");
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void MissingHistoryHasNoRate()
    {
        Assert.Null(CanaryHistory.CumulativeRate(Path.Combine(_dir, "none.jsonl")));
    }

    [Fact]
    public void ExcludedNotAppliedAndNotExercisedTrialsAreNotCounted()
    {
        var path = History(
            """{"name":"a","applied":true,"detected":true}""",
            """{"name":"b","applied":true,"exercised":true,"detected":false}""",
            // 異常が有効にならなかった
            """{"name":"c","applied":false,"detected":false}""",
            // 後からフレームワークの誤りが分かった（検出に見えたが当てにならない）
            """{"name":"d","applied":true,"detected":true,"excluded":true,"note":"…"}""",
            // 異常の箇所を通らなかった（見逃しではない）
            """{"name":"e","applied":true,"exercised":false,"detected":false}""",
            string.Empty);
        Assert.Equal(0.5, CanaryHistory.CumulativeRate(path));
    }

    [Fact]
    public void OnlyUncountedTrialsHaveNoRate()
    {
        var path = History("""{"name":"e","applied":true,"exercised":false,"detected":false}""");
        Assert.Null(CanaryHistory.CumulativeRate(path));
    }

    [Fact]
    public void OnlyTheLastThreeRunsAreCounted()
    {
        // 実行の ID（run）のある記録：古い2回の見逃しは数えず、直近3回だけを見る
        var path = History(
            """{"name":"a","applied":true,"detected":false,"run":"000001-canary"}""",
            """{"name":"b","applied":true,"detected":false,"run":"000002-canary"}""",
            """{"name":"a","applied":true,"detected":true,"run":"000003-canary"}""",
            """{"name":"b","applied":true,"detected":true,"run":"000003-canary"}""",
            """{"name":"a","applied":true,"detected":true,"run":"000004-canary"}""",
            """{"name":"a","applied":true,"detected":false,"run":"000005-canary"}""");
        Assert.Equal(0.75, CanaryHistory.CumulativeRate(path));
    }

    private static readonly string[] LegacyLines =
    [
        // 1回目（a、b）。同じ名前が2度目に出たところで次の実行
        """{"name":"a","at":"2026-11-27T16:09:00+00:00"}""",
        """{"name":"b","at":"2026-11-27T16:10:00+00:00"}""",
        // 2回目（a、b）
        """{"name":"a","at":"2026-11-27T16:12:00+00:00"}""",
        """{"name":"b","at":"2026-11-27T16:13:00+00:00"}""",
        // 3回目（c）：30分以上空いたので、名前が違っても次の実行
        """{"name":"c","at":"2026-11-27T17:00:00+00:00"}""",
        // 4回目（run のある記録に変わった）
        """{"name":"d","run":"000010-canary","at":"2026-11-27T17:01:00+00:00"}""",
        """{"name":"e","run":"000010-canary","at":"2026-11-27T17:02:00+00:00"}""",
    ];

    [Fact]
    public void LegacyEntriesWithoutRunAreSplitByRepeatedNamesOrGaps()
    {
        var entries = LegacyLines.Select(l => JsonNode.Parse(l) ?? new JsonObject()).ToList();

        Assert.Equal("a b c d e", Names(CanaryHistory.RecentEntries(entries, 3)));
        Assert.Equal("d e", Names(CanaryHistory.RecentEntries(entries, 1)));
        Assert.Equal(7, CanaryHistory.RecentEntries(entries, 10).Count);
    }

    private static string Names(IEnumerable<JsonNode> entries) => string.Join(' ', entries.Select(e => e["name"]?.ToString()));

    [Fact]
    public void UnknownExercisedIsCounted()
    {
        // 異常の定義が通った回数を数えていない（hits が null）ものは、従来どおり数える
        Assert.True(CanaryHistory.Counts(JsonNode.Parse("""{"name":"p","applied":true,"detected":false}""") ?? new JsonObject()));
        Assert.False(CanaryHistory.Counts(JsonNode.Parse("""{"name":"p","applied":true,"exercised":false,"detected":false}""") ?? new JsonObject()));
    }
}

/// <summary>校正用バグの品質チェックの結果の保存（第19.5節）。一部だけ確かめ直しても、ほかの結果を消さない。</summary>
public sealed class SeedChecksStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "custos-seeds-" + Guid.NewGuid().ToString("N"), "seeds-check.json");

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_path);
        if (dir != null && Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResultsAreMergedById()
    {
        SeedStore.SaveChecks(_path, [new SeedCheckResult("seed-001", true, true, false, "R1", "V2", "最初"), new SeedCheckResult("seed-002", true, false, false, "R1", "-", "最初")]);
        var merged = SeedStore.SaveChecks(_path, [new SeedCheckResult("seed-002", true, true, false, "R2", "V2", "確かめ直し"), new SeedCheckResult("seed-003", true, true, false, "R1", "V1", "新しい")]);
        Assert.Equal(["seed-001", "seed-002", "seed-003"], merged.Select(c => c.Id));
        var loaded = SeedStore.LoadChecks(_path).ToDictionary(c => c.Id);
        Assert.Equal("R1V2", loaded["seed-001"].Layer);
        Assert.Equal("R2V2", loaded["seed-002"].Layer);
        Assert.Equal("確かめ直し", loaded["seed-002"].Detail);
    }

    [Fact]
    public void SeveralDecksAreTriedAndTheDeckIsKept()
    {
        // 山札（乱数のシード）は以前の唯一の値から 1 ずつ。0 以下でも1通りは試す
        Assert.Equal([20261126L, 20261127L, 20261128L], SeedChecker.RngSeeds(3));
        Assert.Equal([20261126L], SeedChecker.RngSeeds(0));

        SeedStore.SaveChecks(_path, [new SeedCheckResult("seed-069", true, true, false, "R2", "V2", "山札（乱数のシード 20261128）で。", 20261128)]);
        Assert.Equal(20261128, SeedStore.LoadChecks(_path).Single().RngSeed);
    }

    [Fact]
    public void MissingFileIsEmpty()
    {
        Assert.Empty(SeedStore.LoadChecks(_path));
    }
}
