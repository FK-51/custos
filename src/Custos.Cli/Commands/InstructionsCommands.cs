using System.Text;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>
/// 開発エージェント向けの指示（設計書 第20.1節「記録は、フレームワークの動作の副産物として」を、開発エージェントに伝える入口）。
/// custos は AI 向けの指示書（docs/agents/developer.md）を持ち、対象アプリのリポジトリの CLAUDE.md などには、その場所と要点だけを書く。
/// 指示書の中身は custos の版と一緒に変わるので、アプリのリポジトリには写さない。節の中身（要点）はテンプレート（templates/agents/）から作る。
/// </summary>
public static class InstructionsCommands
{
    /// <summary>節の始まりの印。</summary>
    public const string BeginMarker = "<!-- custos:begin";

    /// <summary>節の終わりの印。</summary>
    public const string EndMarker = "<!-- custos:end -->";

    /// <summary>アダプタの節があることを示す印（テンプレート templates/agents/adapter.md の1行目）。もう一度実行したとき、--with を省いても残す。</summary>
    public const string AdapterSectionMarker = "<!-- custos:section adapter -->";

    /// <summary>Claude Code がプロジェクトの指示として読む、もう1つの場所。</summary>
    public const string ClaudeDirFile = ".claude/CLAUDE.md";

    /// <summary>書いてよいファイル（各エージェントが読む指示のファイル）。</summary>
    public static readonly IReadOnlyList<string> KnownFiles = ["CLAUDE.md", ClaudeDirFile, "AGENTS.md", "GEMINI.md"];

    /// <summary>--with に書ける節。</summary>
    public static readonly IReadOnlyList<string> KnownSections = ["adapter"];

    /// <summary>指示書の、custos の中での場所。</summary>
    public static readonly string GuideRelativePath = Path.Combine("docs", "agents", "developer.md");

    /// <summary>アダプタの指示書の、custos の中での場所。</summary>
    public static readonly string AdapterGuideRelativePath = Path.Combine("docs", "agents", "adapter.md");

    /// <summary>節のテンプレートの、custos の中での場所。</summary>
    public static readonly string TemplatesRelativePath = Path.Combine("templates", "agents");

    /// <summary>
    /// custos instructions init [--repo &lt;dir&gt;] [--files CLAUDE.md,.claude/CLAUDE.md,AGENTS.md,GEMINI.md] [--with adapter]：
    /// 開発エージェントの指示のファイルに、custos の AI 向けの指示書を参照する節を書く。既に節があれば書き換える（何度実行してもよい）。
    /// 節の中身はテンプレート（templates/agents/*.md）から作る。--with adapter で、アダプタ（アプリの中の部品）の実装方法と確かめ方の節も足す。
    /// --repo を省くと CUSTOS_APP_REPO。--files を省くと CLAUDE.md（.claude/CLAUDE.md だけがあればそちら）と、既にある AGENTS.md・GEMINI.md。
    /// </summary>
    public static Task<int> InitAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var repoArg = args.Get("repo") ?? Environment.GetEnvironmentVariable("CUSTOS_APP_REPO")
            ?? throw new CustosException("書き込むリポジトリを --repo で指定してください（または環境変数 CUSTOS_APP_REPO）");
        var repo = Path.GetFullPath(repoArg);
        if (!Directory.Exists(repo))
        {
            throw new CustosException($"リポジトリがありません：{repo}");
        }

        RegistryCommands.RefuseReadOnly(repo);
        var sections = args.Get("with") is { } with
            ? with.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
        foreach (var section in sections)
        {
            if (!KnownSections.Contains(section, StringComparer.Ordinal))
            {
                throw new CustosException($"--with に書けるのは {string.Join("、", KnownSections)} だけです：{section}");
            }
        }

        var guides = LocateGuides();
        var files = args.Get("files") is { } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : DefaultFiles(repo);
        foreach (var file in files)
        {
            if (!KnownFiles.Contains(file, StringComparer.Ordinal))
            {
                throw new CustosException($"書けるのは {string.Join("、", KnownFiles)} だけです：{file}");
            }
        }

        foreach (var file in files)
        {
            var path = Path.Combine(repo, file);
            var before = File.Exists(path) ? File.ReadAllText(path) : null;
            var after = Apply(before, guides, sections.Contains("adapter", StringComparer.Ordinal));
            if (after == before)
            {
                CliContext.Out($"{file}：変更なし（custos の節は最新）");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? repo);
            File.WriteAllText(path, after, new UTF8Encoding(false));
            var adapter = after.Contains(AdapterSectionMarker, StringComparison.Ordinal) ? "（アダプタの節を含む）" : string.Empty;
            CliContext.Out($"{file}：custos の節を{(before == null ? "書いた（新しいファイル）" : before.Contains(BeginMarker, StringComparison.Ordinal) ? "書き換えた" : "足した")}{adapter}");
        }

        CliContext.Out($"指示書：{guides.Developer}");
        CliContext.Out($"アダプタの指示書：{guides.Adapter}");
        CliContext.Out("リポジトリに入れるときは、custos commit --type chore -m \"開発エージェントに custos の指示書を参照させる\" でコミットしてください。");
        CliContext.Out("custos が役（探索役・修正役など）を動かすときは、これらのファイルを隠してから起動します（役には読ませない）。");
        return Task.FromResult(0);
    }

    /// <summary>
    /// --files を省いたときに書くファイル：CLAUDE.md（.claude/CLAUDE.md だけがあれば、そちら。同じ指示を2か所に置かない）と、既にある AGENTS.md・GEMINI.md。
    /// </summary>
    public static List<string> DefaultFiles(string repo)
    {
        var claude = !File.Exists(Path.Combine(repo, "CLAUDE.md")) && File.Exists(Path.Combine(repo, ClaudeDirFile)) ? ClaudeDirFile : "CLAUDE.md";
        return KnownFiles.Where(f => f == claude || (f is not ("CLAUDE.md" or ClaudeDirFile) && File.Exists(Path.Combine(repo, f)))).ToList();
    }

    /// <summary>指示書とテンプレートの場所。</summary>
    public sealed record Guides(string Developer, string Adapter, string Templates);

    /// <summary>指示書の場所（開発エージェント向け）。</summary>
    public static string LocateGuide() => LocateGuides().Developer;

    /// <summary>
    /// 指示書とテンプレートの場所。CUSTOS_FRAMEWORK_REPO、実行ファイルから上にたどったフレームワークのリポジトリ、実行ファイルの隣（custos を入れた場所）の順に探し、
    /// 指示書とテンプレートがすべてそろっている最初の場所を使う。
    /// </summary>
    public static Guides LocateGuides()
    {
        var roots = new List<string>();
        if (Environment.GetEnvironmentVariable("CUSTOS_FRAMEWORK_REPO") is { Length: > 0 } framework)
        {
            roots.Add(framework);
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Custos.slnx")))
            {
                roots.Add(dir.FullName);
                break;
            }
        }

        roots.Add(AppContext.BaseDirectory);
        foreach (var root in roots.Select(Path.GetFullPath))
        {
            var guides = new Guides(Path.Combine(root, GuideRelativePath), Path.Combine(root, AdapterGuideRelativePath), Path.Combine(root, TemplatesRelativePath));
            if (File.Exists(guides.Developer) && File.Exists(guides.Adapter)
                && File.Exists(Path.Combine(guides.Templates, "developer.md")) && File.Exists(Path.Combine(guides.Templates, "adapter.md")))
            {
                return guides;
            }
        }

        throw new CustosException("custos の AI 向けの指示書とテンプレートが見つかりません（探した場所：" + string.Join("、", roots) + "）");
    }

    /// <summary>テンプレートを読み、{{developer_guide}}・{{adapter_guide}} を埋める。</summary>
    public static string Render(Guides guides, string template) =>
        File.ReadAllText(Path.Combine(guides.Templates, template + ".md"))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("{{developer_guide}}", guides.Developer, StringComparison.Ordinal)
            .Replace("{{adapter_guide}}", guides.Adapter, StringComparison.Ordinal)
            .TrimEnd('\n');

    /// <summary>指示のファイルに書く節（開発エージェント向けの節と、withAdapter ならアダプタの節）。</summary>
    public static string Block(Guides guides, bool withAdapter)
    {
        ArgumentNullException.ThrowIfNull(guides);
        var command = withAdapter ? "custos instructions init --with adapter" : "custos instructions init";
        var text = new StringBuilder();
        text.Append(BeginMarker).Append('（').Append(command).Append(" が書いた節。指示書の場所が変わったら、このコマンドをもう一度実行する） -->\n");
        text.Append(Render(guides, "developer")).Append('\n');
        if (withAdapter)
        {
            text.Append('\n').Append(Render(guides, "adapter")).Append('\n');
        }

        text.Append(EndMarker);
        return text.ToString();
    }

    /// <summary>
    /// 指示のファイルの中身に節を入れる。既に節（始まりと終わりの印）があれば、その範囲だけを書き換える。なければ末尾に足す。
    /// ファイルがなければ（existing が null）、節だけのファイルにする。既にある節にアダプタの節があれば、withAdapter を省いても残す。
    /// </summary>
    public static string Apply(string? existing, Guides guides, bool withAdapter = false)
    {
        if (existing == null)
        {
            return Block(guides, withAdapter) + "\n";
        }

        var start = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : existing.IndexOf(EndMarker, start, StringComparison.Ordinal);
        if (start >= 0 && end >= 0)
        {
            var keepAdapter = withAdapter || existing[start..end].Contains(AdapterSectionMarker, StringComparison.Ordinal);
            return existing[..start] + Block(guides, keepAdapter) + existing[(end + EndMarker.Length)..];
        }

        var separator = existing.Length == 0 ? string.Empty : existing.EndsWith("\n\n", StringComparison.Ordinal) ? string.Empty : existing.EndsWith('\n') ? "\n" : "\n\n";
        return existing + separator + Block(guides, withAdapter) + "\n";
    }
}
