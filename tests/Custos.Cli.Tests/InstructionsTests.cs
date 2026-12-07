using Custos.Cli.Commands;

namespace Custos.Cli.Tests;

/// <summary>
/// custos instructions init：開発エージェントの指示のファイル（CLAUDE.md など）に、custos の AI 向けの指示書を参照する節を書く。
/// 何度実行しても節は1つで、節の外は変えない。
/// </summary>
public sealed class InstructionsTests : IDisposable
{
    private const string Guide = "/opt/custos/docs/agents/developer.md";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-instructions-" + Guid.NewGuid().ToString("N"));

    public InstructionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ANewFileHasOnlyTheBlock()
    {
        var text = InstructionsCommands.Apply(null, Guide);
        Assert.StartsWith(InstructionsCommands.BeginMarker, text, StringComparison.Ordinal);
        Assert.EndsWith(InstructionsCommands.EndMarker + "\n", text, StringComparison.Ordinal);
        Assert.Contains("`" + Guide + "`", text, StringComparison.Ordinal);
        Assert.Contains("custos commit --type", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBlockIsAppendedOnceAndReplacedInPlace()
    {
        var original = "# アプリの指示\n\n- テストは npm test で動かす\n";
        var first = InstructionsCommands.Apply(original, Guide);
        Assert.StartsWith(original + "\n" + InstructionsCommands.BeginMarker, first, StringComparison.Ordinal);

        // もう一度：変わらない
        Assert.Equal(first, InstructionsCommands.Apply(first, Guide));

        // 節の後ろに書き足したものと、場所の変更
        var edited = first + "\n## そのほか\n\n- 追記\n";
        var moved = InstructionsCommands.Apply(edited, "/usr/local/lib/custos/docs/agents/developer.md");
        Assert.Equal(2, moved.Split(InstructionsCommands.BeginMarker).Length);
        Assert.Contains("/usr/local/lib/custos/docs/agents/developer.md", moved, StringComparison.Ordinal);
        Assert.DoesNotContain(Guide, moved, StringComparison.Ordinal);
        Assert.StartsWith(original, moved, StringComparison.Ordinal);
        Assert.EndsWith("## そのほか\n\n- 追記\n", moved, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultFilesAreClaudeMdAndTheOnesThatExist()
    {
        Assert.Equal(["CLAUDE.md"], InstructionsCommands.DefaultFiles(_dir));
        File.WriteAllText(Path.Combine(_dir, "AGENTS.md"), "x");
        Assert.Equal(["CLAUDE.md", "AGENTS.md"], InstructionsCommands.DefaultFiles(_dir));
    }

    [Fact]
    public void TheGuideShipsWithTheFramework()
    {
        var guide = InstructionsCommands.LocateGuide();
        Assert.True(File.Exists(guide));
        Assert.Contains("custos commit", File.ReadAllText(guide), StringComparison.Ordinal);

        // 実行ファイルの隣（custos を入れた場所）にも置かれる
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, InstructionsCommands.GuideRelativePath)));
    }
}
