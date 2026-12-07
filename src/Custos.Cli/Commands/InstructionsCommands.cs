using System.Text;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>
/// 開発エージェント向けの指示（設計書 第20.1節「記録は、フレームワークの動作の副産物として」を、開発エージェントに伝える入口）。
/// custos は AI 向けの指示書（docs/agents/developer.md）を持ち、対象アプリのリポジトリの CLAUDE.md などには、その場所と要点だけを書く。
/// 指示書の中身は custos の版と一緒に変わるので、アプリのリポジトリには写さない。
/// </summary>
public static class InstructionsCommands
{
    /// <summary>節の始まりの印。</summary>
    public const string BeginMarker = "<!-- custos:begin";

    /// <summary>節の終わりの印。</summary>
    public const string EndMarker = "<!-- custos:end -->";

    /// <summary>書いてよいファイル（各エージェントが読む指示のファイル）。</summary>
    public static readonly IReadOnlyList<string> KnownFiles = ["CLAUDE.md", "AGENTS.md", "GEMINI.md"];

    /// <summary>指示書の、custos の中での場所。</summary>
    public static readonly string GuideRelativePath = Path.Combine("docs", "agents", "developer.md");

    /// <summary>
    /// custos instructions init [--repo &lt;dir&gt;] [--files CLAUDE.md,AGENTS.md,GEMINI.md]：
    /// 開発エージェントの指示のファイルに、custos の AI 向けの指示書を参照する節を書く。既に節があれば書き換える（何度実行してもよい）。
    /// --repo を省くと CUSTOS_APP_REPO。--files を省くと CLAUDE.md と、既にある AGENTS.md・GEMINI.md。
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
        var guide = LocateGuide();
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
            var after = Apply(before, guide);
            if (after == before)
            {
                CliContext.Out($"{file}：変更なし（custos の節は最新）");
                continue;
            }

            File.WriteAllText(path, after, new UTF8Encoding(false));
            CliContext.Out($"{file}：custos の節を{(before == null ? "書いた（新しいファイル）" : before.Contains(BeginMarker, StringComparison.Ordinal) ? "書き換えた" : "足した")}");
        }

        CliContext.Out($"指示書：{guide}");
        CliContext.Out("リポジトリに入れるときは、custos commit --type chore -m \"開発エージェントに custos の指示書を参照させる\" でコミットしてください。");
        CliContext.Out("custos が役（探索役・修正役など）を動かすときは、これらのファイルを隠してから起動します（役には読ませない）。");
        return Task.FromResult(0);
    }

    /// <summary>--files を省いたときに書くファイル：CLAUDE.md と、既にある AGENTS.md・GEMINI.md。</summary>
    public static List<string> DefaultFiles(string repo) =>
        KnownFiles.Where(f => f == "CLAUDE.md" || File.Exists(Path.Combine(repo, f))).ToList();

    /// <summary>
    /// 指示書の場所。CUSTOS_FRAMEWORK_REPO、実行ファイルから上にたどったフレームワークのリポジトリ、実行ファイルの隣（custos を入れた場所）の順に探す。
    /// </summary>
    public static string LocateGuide()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("CUSTOS_FRAMEWORK_REPO") is { Length: > 0 } framework)
        {
            candidates.Add(Path.Combine(framework, GuideRelativePath));
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Custos.slnx")))
            {
                candidates.Add(Path.Combine(dir.FullName, GuideRelativePath));
                break;
            }
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, GuideRelativePath));
        return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists)
            ?? throw new CustosException("custos の AI 向けの指示書が見つかりません（探した場所：" + string.Join("、", candidates) + "）");
    }

    /// <summary>指示のファイルに書く節。</summary>
    public static string Block(string guidePath) =>
        $"""
        {BeginMarker}（custos instructions init が書いた節。指示書の場所が変わったら、このコマンドをもう一度実行する） -->
        ## custos（検証の仕組み）

        このリポジトリは custos で検証しています。作業を始める前に、custos の AI 向けの指示書を読み、それに従ってください。

        - 指示書：`{guidePath}`
        - 要点：コミットは `git commit` ではなく `custos commit --type <feat|fix|refactor|test|chore> -m "<説明>"` で行う。実装中に見つけて直したバグは、`fix` でコミットする（それがバグの登録になる）。
        {EndMarker}
        """.Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>
    /// 指示のファイルの中身に節を入れる。既に節（始まりと終わりの印）があれば、その範囲だけを書き換える。なければ末尾に足す。
    /// ファイルがなければ（existing が null）、節だけのファイルにする。
    /// </summary>
    public static string Apply(string? existing, string guidePath)
    {
        var block = Block(guidePath);
        if (existing == null)
        {
            return block + "\n";
        }

        var start = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : existing.IndexOf(EndMarker, start, StringComparison.Ordinal);
        if (start >= 0 && end >= 0)
        {
            return existing[..start] + block + existing[(end + EndMarker.Length)..];
        }

        var separator = existing.Length == 0 ? string.Empty : existing.EndsWith("\n\n", StringComparison.Ordinal) ? string.Empty : existing.EndsWith('\n') ? "\n" : "\n\n";
        return existing + separator + block + "\n";
    }
}
