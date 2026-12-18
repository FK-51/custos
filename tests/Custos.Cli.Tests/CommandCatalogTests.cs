using Custos.Cli.Commands;

namespace Custos.Cli.Tests;

/// <summary>custos commands --json：画面のボタンの元。すべてのコマンドが群に入り、引数が要るかと、よく使う指定が正しい。</summary>
public sealed class CommandCatalogTests
{
    [Fact]
    public void EveryCommandBelongsToAGroup()
    {
        var entries = CommandCatalog.Entries(CommandTable.Build());
        Assert.Equal(CommandTable.Build().Count, entries.Count);
        Assert.DoesNotContain(entries, e => e.Group == "そのほか");
        Assert.All(entries, e => Assert.Contains(e.Group, CommandCatalog.Groups));
    }

    [Fact]
    public void RequiredArgumentsAreDetectedOutsideBrackets()
    {
        Assert.False(CommandCatalog.NeedsArguments("conformance", "conformance [--item A-1,B-2] [--break <壊し方>] [--all-breakage]"));
        Assert.False(CommandCatalog.NeedsArguments("stage1", "stage1"));
        Assert.False(CommandCatalog.NeedsArguments("up", "up [--build production|test] [--profile <名前>] [--break <壊し方>]... [--egress]"));
        Assert.True(CommandCatalog.NeedsArguments("testapi check", "testapi check --url <管理用の口> [--public-url <口>]"));
        Assert.True(CommandCatalog.NeedsArguments("reset", "reset <名前>"));
        Assert.False(CommandCatalog.NeedsArguments("selftest", "selftest [--data-dir-selftest <dir>] [--keep] [--onboarding [--no-baseline] [--seed N]]"));
    }

    [Fact]
    public void PresetsBelongToRealCommandsAndOnlyTheServerIsMarked()
    {
        var entries = CommandCatalog.Entries(CommandTable.Build());
        var conformance = entries.Single(e => e.Name == "conformance");
        Assert.Contains(conformance.Presets, p => p.Args.SequenceEqual(["--stage", "0"]));
        Assert.Equal(["dashboard"], entries.Where(e => e.Server).Select(e => e.Name));
        Assert.True(entries.Single(e => e.Name == "testapi check").NeedsArguments);
    }
}
