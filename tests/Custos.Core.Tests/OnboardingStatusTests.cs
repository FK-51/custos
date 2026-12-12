using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Onboarding;

namespace Custos.Core.Tests;

/// <summary>「導入中」の条件（設計書 第17.5節）と、下書きの一覧の読み書き・判断の引き継ぎ（第24.10節、作業指示書 タスク6）。</summary>
public sealed class OnboardingStatusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "custos-onboarding-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Config(bool withAuthority)
    {
        var dir = Path.Combine(_root, "verify", "config");
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles(Path.Combine(ConfigDefaultsTests.RepositoryRoot(), "reference-app", "verify", "config")))
        {
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
        }

        if (!withAuthority)
        {
            File.Delete(Path.Combine(dir, "authority.yaml"));
        }

        return dir;
    }

    private void Pending(string run, int count)
    {
        var dir = Path.Combine(_root, "results", "runs", run);
        Directory.CreateDirectory(dir);
        var list = count == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["declaration"] = "visibility view.my_hands", ["findings"] = count });
        File.WriteAllText(Path.Combine(dir, "pending-declarations.json"), list.ToJsonString());
    }

    private static DraftItem Item(string path, string value, DraftDirection direction, DraftStatus status = DraftStatus.Pending) =>
        new(DraftItem.MakeId("authority.yaml", path, value), "authority.yaml", path, value, direction, ["observation"], "estimated", ["seq:12"], status, "テスト");

    [Fact]
    public void AllThreeConditionsMustHold()
    {
        var verify = Path.Combine(_root, "verify");
        var results = Path.Combine(_root, "results");
        var missingAuthority = OnboardingStatus.Evaluate(ConfigLoader.Load(Config(withAuthority: false)).Require(), verify, results);
        Assert.True(missingAuthority.Onboarding);
        Assert.Contains(missingAuthority.Reasons, r => r.Contains("authority.yaml", StringComparison.Ordinal));
        Assert.Contains(missingAuthority.Reasons, r => r.Contains("宣言待ちを数えた結果がない", StringComparison.Ordinal));

        var config = ConfigLoader.Load(Config(withAuthority: true)).Require();
        Pending("0001-stage1", 3);
        var pending = OnboardingStatus.Evaluate(config, verify, results);
        Assert.True(pending.Onboarding);
        Assert.Equal(3, pending.PendingDeclarations);

        // 最新の結果で 0 件になれば、条件の一つを満たす
        Pending("0002-stage1", 0);
        new DraftIndex(DateTimeOffset.UtcNow, ["s1"], [Item("state.view.my_hands.visibility", "owner", DraftDirection.Neutral)]).Save(verify);
        var drafts = OnboardingStatus.Evaluate(config, verify, results);
        Assert.True(drafts.Onboarding);
        Assert.Equal(1, drafts.UnprocessedDrafts);

        new DraftIndex(DateTimeOffset.UtcNow, ["s1"], [Item("state.view.my_hands.visibility", "owner", DraftDirection.Neutral, DraftStatus.Accepted)]).Save(verify);
        var done = OnboardingStatus.Evaluate(config, verify, results);
        Assert.False(done.Onboarding, string.Join("、", done.Reasons));
    }

    [Fact]
    public void TheIndexRoundTripsAndCarriesDecisions()
    {
        var verify = Path.Combine(_root, "verify");
        var accepted = Item("state.view.my_hands.visibility", "owner", DraftDirection.Neutral, DraftStatus.Accepted) with { Reason = "手札は本人だけ" };
        var rejected = Item("sent.yourTurn.paths", "$.now.opponentHand", DraftDirection.Loosen, DraftStatus.Rejected) with { Reason = "相手の手札は送ってはいけない" };
        var dropped = Item("inputs.event ready.accepts", "roomId", DraftDirection.Loosen);
        var before = new DraftIndex(DateTimeOffset.UtcNow, ["s1"], [accepted, rejected, dropped]);
        before.Save(verify);
        var loaded = DraftIndex.Load(verify);
        Assert.Equal(before.ToYaml(), loaded.ToYaml());

        // 回し直し：判断した項目は引き継ぎ、増えたもの・消えたものが分かる
        var added = Item("inputs.event joinRoom.accepts", "roomId", DraftDirection.Loosen);
        var fresh = new DraftIndex(DateTimeOffset.UtcNow, ["s1", "s2"], [accepted with { Status = DraftStatus.Pending, Reason = null }, rejected with { Status = DraftStatus.Pending, Reason = null }, added]);
        var (carried, newIds, removedIds) = DraftIndex.Carry(loaded, fresh);
        Assert.Equal(DraftStatus.Accepted, carried.Items.Single(i => i.Id == accepted.Id).Status);
        Assert.Equal("相手の手札は送ってはいけない", carried.Items.Single(i => i.Id == rejected.Id).Reason);
        Assert.Equal([added.Id], newIds);
        Assert.Equal([dropped.Id], removedIds);
        Assert.Equal(1, carried.Unprocessed);
    }

    [Fact]
    public void IdsDependOnTargetAndContent()
    {
        Assert.Equal(DraftItem.MakeId("a.yaml", "x", "1"), DraftItem.MakeId("a.yaml", "x", "1"));
        Assert.NotEqual(DraftItem.MakeId("a.yaml", "x", "1"), DraftItem.MakeId("a.yaml", "x", "2"));
        Assert.True(Item("state.k.visibility", "all", DraftDirection.Loosen).WithoutRulesBasis);
    }
}
