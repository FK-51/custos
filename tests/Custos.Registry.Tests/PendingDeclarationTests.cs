using Custos.Core.Config;
using Custos.Core.Judging;
using Custos.Registry.Bugs;

namespace Custos.Registry.Tests;

/// <summary>
/// 「宣言待ち」（設計書 第24.11節、作業指示書 制約6）：宣言がないことだけが原因の指摘は登録簿に入れず、
/// 人間が書いた宣言に基づく指摘は、いままでどおり不具合として登録する。
/// </summary>
public class PendingDeclarationTests
{
    private static Finding Leak(string key, bool declared) =>
        Finding.Create("secret_leak", "secret_to_other", Severity.Critical, 1, "hidden_info", $"本人にだけ送ってよい値 {key} が漏れた", null, [], key) with { PendingDeclaration = declared ? null : "visibility " + key };

    [Fact]
    public void PendingDeclarationsAreNotRegistered()
    {
        using var temp = new TempDir();
        var admin = BugRegistry.OpenAdmin(temp.Paths().RegistryDb);
        var findings = new[] { Leak("view.my_hands", declared: false), Leak("view.my_hands", declared: false), Leak("player.reconnect_token", declared: true) };
        var registered = FindingRegistrar.Register(admin, findings, "custos-test");
        var bug = Assert.Single(registered);
        Assert.Equal(Leak("player.reconnect_token", true).Fingerprint, bug.Fingerprint);
        Assert.Single(admin.List());

        var pending = Findings.PendingDeclarations(findings);
        var (declaration, count, _) = Assert.Single(pending);
        Assert.Equal("visibility view.my_hands", declaration);
        Assert.Equal(1, count);
    }

    [Fact]
    public void DeclaringTheVisibilityTurnsTheSameFindingIntoABug()
    {
        using var temp = new TempDir();
        var admin = BugRegistry.OpenAdmin(temp.Paths().RegistryDb);
        Assert.Empty(FindingRegistrar.Register(admin, [Leak("view.my_hands", declared: false)], "custos-test"));
        var registered = FindingRegistrar.Register(admin, [Leak("view.my_hands", declared: true)], "custos-test");
        Assert.True(Assert.Single(registered).Created);
    }
}
