using Custos.Cli.Commands;

namespace Custos.Cli.Tests;

/// <summary>
/// custos instructions init：開発エージェントの指示のファイル（CLAUDE.md など）に、custos の AI 向けの指示書を参照する節を、テンプレートから書く。
/// 何度実行しても節は1つで、節の外は変えない。--with adapter でアダプタの節を足し、もう一度実行しても残る。
/// </summary>
public sealed class InstructionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-instructions-" + Guid.NewGuid().ToString("N"));

    private readonly InstructionsCommands.Guides _guides;

    public InstructionsTests()
    {
        Directory.CreateDirectory(_dir);
        var shipped = InstructionsCommands.LocateGuides();
        _guides = new InstructionsCommands.Guides("/opt/custos/docs/agents/developer.md", "/opt/custos/docs/agents/adapter.md", shipped.Templates);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ANewFileHasOnlyTheBlock()
    {
        var text = InstructionsCommands.Apply(null, _guides);
        Assert.StartsWith(InstructionsCommands.BeginMarker, text, StringComparison.Ordinal);
        Assert.EndsWith(InstructionsCommands.EndMarker + "\n", text, StringComparison.Ordinal);
        Assert.Contains("`" + _guides.Developer + "`", text, StringComparison.Ordinal);
        Assert.Contains("custos commit --type", text, StringComparison.Ordinal);
        Assert.DoesNotContain(InstructionsCommands.AdapterSectionMarker, text, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBlockIsAppendedOnceAndReplacedInPlace()
    {
        var original = "# アプリの指示\n\n- テストは npm test で動かす\n";
        var first = InstructionsCommands.Apply(original, _guides);
        Assert.StartsWith(original + "\n" + InstructionsCommands.BeginMarker, first, StringComparison.Ordinal);

        // もう一度：変わらない
        Assert.Equal(first, InstructionsCommands.Apply(first, _guides));

        // 節の後ろに書き足したものと、場所の変更
        var edited = first + "\n## そのほか\n\n- 追記\n";
        var movedGuides = _guides with { Developer = "/usr/local/lib/custos/docs/agents/developer.md" };
        var moved = InstructionsCommands.Apply(edited, movedGuides);
        Assert.Equal(2, moved.Split(InstructionsCommands.BeginMarker).Length);
        Assert.Contains("/usr/local/lib/custos/docs/agents/developer.md", moved, StringComparison.Ordinal);
        Assert.DoesNotContain(_guides.Developer, moved, StringComparison.Ordinal);
        Assert.StartsWith(original, moved, StringComparison.Ordinal);
        Assert.EndsWith("## そのほか\n\n- 追記\n", moved, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAdapterSectionComesFromTheTemplateAndStays()
    {
        var text = InstructionsCommands.Apply("# 指示\n", _guides, withAdapter: true);
        Assert.Contains(InstructionsCommands.AdapterSectionMarker, text, StringComparison.Ordinal);
        Assert.Contains("`" + _guides.Adapter + "`", text, StringComparison.Ordinal);
        Assert.Contains("/__verify/settle", text, StringComparison.Ordinal);
        Assert.Contains("custos testapi check", text, StringComparison.Ordinal);
        Assert.Contains("custos conformance --item A-1,A-5,B-2,B-3,D-3,E-5", text, StringComparison.Ordinal);
        Assert.Contains("custos instructions init --with adapter", text, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", text, StringComparison.Ordinal);

        // 節は1つのまま、もう一度実行しても（--with を省いても）アダプタの節は残る
        var again = InstructionsCommands.Apply(text, _guides);
        Assert.Equal(text, again);
        Assert.Equal(2, again.Split(InstructionsCommands.BeginMarker).Length);
    }

    [Fact]
    public void DefaultFilesAreClaudeMdAndTheOnesThatExist()
    {
        Assert.Equal(["CLAUDE.md"], InstructionsCommands.DefaultFiles(_dir));
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "x");
        Assert.Equal(["CLAUDE.md", "AGENTS.md"], InstructionsCommands.DefaultFiles(_dir));
    }

    [Fact]
    public void ClaudeDirFileIsUsedWhenItIsTheOnlyClaudeFile()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".claude"));
        File.WriteAllText(Path.Combine(_dir, InstructionsCommands.ClaudeDirFile), "# 指示\n");
        Assert.Equal([InstructionsCommands.ClaudeDirFile], InstructionsCommands.DefaultFiles(_dir));

        // 直下の CLAUDE.md があれば、そちら（同じ指示を2か所に置かない）
        File.WriteAllText(Path.Combine(_dir, "CLAUDE.md"), "x");
        Assert.Equal(["CLAUDE.md"], InstructionsCommands.DefaultFiles(_dir));
        Assert.Contains(InstructionsCommands.ClaudeDirFile, InstructionsCommands.KnownFiles);
    }

    [Fact]
    public void TheGuidesShipWithTheFramework()
    {
        var guides = InstructionsCommands.LocateGuides();
        Assert.True(File.Exists(guides.Developer));
        Assert.Contains("custos commit", File.ReadAllText(guides.Developer), StringComparison.Ordinal);
        Assert.Contains("/__verify/capabilities", File.ReadAllText(guides.Adapter), StringComparison.Ordinal);

        // 実行ファイルの隣（custos を入れた場所）にも置かれる
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, InstructionsCommands.GuideRelativePath)));
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, InstructionsCommands.AdapterGuideRelativePath)));
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, InstructionsCommands.TemplatesRelativePath, "adapter.md")));
    }
}
