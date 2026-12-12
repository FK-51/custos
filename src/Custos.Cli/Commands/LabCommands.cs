using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>段階0の土台のコマンド（段階0の指示書 付録A）。</summary>
public static class LabCommands
{
    /// <summary>custos config check。</summary>
    public static Task<int> ConfigCheckAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = context.ConfigResult;
        foreach (var error in result.FormatErrors)
        {
            CliContext.Out("書式の誤り：" + error);
        }

        foreach (var error in result.ReferenceErrors)
        {
            CliContext.Out("参照の誤り：" + error);
        }

        foreach (var warning in result.Warnings)
        {
            CliContext.Out("警告：" + warning);
        }

        // 「未確認」の値（custos init が書いた、確実でない値。設計書 第24.9節）
        var unconfirmed = Custos.Core.Onboarding.InitWriter.Unconfirmed(result.Config?.Directory ?? context.Workspace.ConfigDir);
        if (unconfirmed.Count > 0)
        {
            CliContext.Out($"未確認の値が {unconfirmed.Count} 個あります（確かめたら、コメントの「未確認」を消す）：");
            foreach (var (file, line, text) in unconfirmed)
            {
                CliContext.Out($"  {file}:{line}: {text}");
            }
        }

        if (result.Ok && result.Config != null)
        {
            CliContext.Out($"設定は書式に合っています（{result.Config.FileHashes.Count} ファイル、ハッシュ {result.Config.Hash[..16]}）");
            return Task.FromResult(0);
        }

        CliContext.Out($"設定に誤りがあります（書式 {result.FormatErrors.Count} 件、参照 {result.ReferenceErrors.Count} 件）");
        return Task.FromResult(1);
    }

    /// <summary>
    /// custos config show --effective [--file &lt;名前&gt;]：実際に使われる設定を、値ごとの出どころ（既定値か、どのファイルか）と一緒に表示する（設計書 第24.12節）。
    /// </summary>
    public static Task<int> ConfigShowAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        if (!args.Flag("effective"))
        {
            throw new CustosException("いまは --effective だけに対応しています（custos config show --effective [--file <名前>]）");
        }

        var config = context.Config;
        var only = args.Get("file");
        var shown = 0;
        foreach (var file in config.Effective.Where(f => only == null || f.Name == only))
        {
            CliContext.Out(ConfigDefaults.Render(file));
            shown++;
        }

        if (only != null && shown == 0)
        {
            var path = Path.Combine(config.Directory, only);
            if (!File.Exists(path))
            {
                throw new CustosException($"{only} はありません（既定値を持つのは {string.Join("、", ConfigDefaults.ConfigFiles)}）");
            }

            CliContext.Out($"# {only}（ファイルのまま。既定値はない）");
            CliContext.Out(File.ReadAllText(path));
            return Task.FromResult(0);
        }

        CliContext.Out($"state.yaml：{config.StateOrigin switch { "file" => "検証用リポジトリのファイル", "generated" => "DB のスキーマから作ったもの（<data>/generated/state.yaml）", _ => "なし（custos up の後に DB のスキーマから作る）" }}");
        CliContext.Out($"authority.yaml：{(config.AuthorityDeclared ? "検証用リポジトリのファイル" : "なし（宣言が空の権威マップ。すべて最も厳しい扱い）")}");
        CliContext.Out($"設定のハッシュ：{config.Hash}（使った既定値を含む）");
        return Task.FromResult(0);
    }

    /// <summary>custos up。</summary>
    public static async Task<int> UpAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var breakage = args.All("break").ToHashSet(StringComparer.Ordinal);
        var known = context.Conformance.Breakages;
        foreach (var name in breakage)
        {
            if (!known.Contains(name))
            {
                throw new CustosException($"知らない壊し方です：{name}（{string.Join(", ", known)}）");
            }
        }

        var state = await context.Environment.UpAsync(new EnvironmentOptions(args.Get("build") ?? "production", breakage, args.Get("profile"), args.Flag("rebuild"), args.Flag("egress")), cancellationToken).ConfigureAwait(false);
        CliContext.Out($"検証環境を起動しました：{state.Project}（セッション {state.SessionId}）");
        CliContext.Out($"  アプリ：{state.AppImage}");
        CliContext.Out($"  利用者側から見た URL：{state.PublicUrl}");
        CliContext.Out($"  通信の記録：{state.RecordsDir}");
        return 0;
    }

    /// <summary>custos down。</summary>
    public static async Task<int> DownAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await context.Environment.DownAsync(cancellationToken).ConfigureAwait(false);
        CliContext.Out("検証環境を片付けました");
        return 0;
    }

    /// <summary>custos status。</summary>
    public static async Task<int> StatusAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Environment.Current == null)
        {
            CliContext.Out("検証環境は起動していません");
            return 1;
        }

        CliContext.OutJson(await context.Environment.StatusAsync(cancellationToken).ConfigureAwait(false));
        return 0;
    }

    /// <summary>custos snapshot save。</summary>
    public static async Task<int> SnapshotSaveAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var name = args.Arg(0, "スナップショットの名前");
        var settle = await context.Environment.SettleAsync(TimeSpan.FromMilliseconds(args.Number("quiet-ms", 500)), TimeSpan.FromMilliseconds(args.Number("timeout-ms", 20000)), cancellationToken).ConfigureAwait(false);
        if (!settle.Settled)
        {
            throw new CustosException("通信が止まらないので、スナップショットを取れません：" + settle.Detail);
        }

        var info = await context.Environment.SnapshotSaveAsync(name, args.Flag("overwrite"), cancellationToken).ConfigureAwait(false);
        CliContext.Out($"スナップショット {info.Name} を取りました：{string.Join(", ", info.Tables.Select(t => $"{t.Key}={t.Value}"))}");
        return 0;
    }

    /// <summary>custos snapshot list。</summary>
    public static Task<int> SnapshotListAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var info in context.Environment.Snapshots())
        {
            CliContext.Out($"{info.Name}\t{info.CreatedAt:yyyy-MM-dd HH:mm:ss}\t{string.Join(", ", info.Tables.Select(t => $"{t.Key}={t.Value}"))}");
        }

        return Task.FromResult(0);
    }

    /// <summary>custos reset。</summary>
    public static async Task<int> ResetAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var result = await context.Environment.ResetAsync(args.Arg(0, "スナップショットの名前"), cancellationToken).ConfigureAwait(false);
        CliContext.OutJson(result);
        return result["matches"]?.GetValue<bool>() == true ? 0 : 1;
    }

    /// <summary>custos settle。</summary>
    public static async Task<int> SettleAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var result = await context.Environment.SettleAsync(TimeSpan.FromMilliseconds(args.Number("quiet-ms", 500)), TimeSpan.FromMilliseconds(args.Number("timeout-ms", 15000)), cancellationToken).ConfigureAwait(false);
        CliContext.Out($"{(result.Settled ? "止まりました" : "止まりませんでした")}（{result.WaitedMs:0} ms）：{result.Detail}");
        return result.Settled ? 0 : 1;
    }

    /// <summary>custos state get。</summary>
    public static async Task<int> StateGetAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var name = args.Arg(0, "状態のキー");
        if (!context.Config.State.Keys.TryGetValue(name, out var key))
        {
            throw new CustosException($"state.yaml にないキーです：{name}");
        }

        var report = await context.Environment.ReadStateAsync([key], args.Get("page") ?? "main", cancellationToken).ConfigureAwait(false);
        CliContext.Out(report.Text);
        return report.Ok ? 0 : 1;
    }

    /// <summary>custos state dump。</summary>
    public static async Task<int> StateDumpAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var keys = context.Config.State.Keys.Values.Where(k => k.Source is not DomSource).ToList();
        var report = await context.Environment.ReadStateAsync(keys, "main", cancellationToken).ConfigureAwait(false);
        CliContext.Out(report.Text);
        return 0;
    }

    /// <summary>custos record show。</summary>
    public static Task<int> RecordShowAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var query = new RecordQuery(args.Number("since", 0), args.Get("event"), args.Flag("all"), args.Flag("raw"));
        foreach (var line in context.Environment.FormatRecords(query))
        {
            CliContext.Out(line);
        }

        return Task.FromResult(0);
    }

    /// <summary>
    /// custos record facts [--since N] [--check]：ドライバが生の記録から作った事実（1件1行）。--check なら、いままでの記録（events.jsonl）と
    /// 1対1に対応するかを比べる（アダプタ適合キットの作業指示書 タスク3。作り替えの間だけの確かめ）。一致しなければ終了コード 1。
    /// </summary>
    public static Task<int> RecordFactsAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        if (context.Environment is not Custos.Core.Adapters.IFactsDiagnostics diagnostics)
        {
            throw new CustosException("このアダプタは事実を出しません");
        }

        var lines = diagnostics.Facts(args.Number("since", 0), args.Flag("check"), args.Get("session"));
        foreach (var line in lines)
        {
            CliContext.Out(line);
        }

        return Task.FromResult(args.Flag("check") && lines.Any(l => l.StartsWith("# 事実にない行", StringComparison.Ordinal) || l.StartsWith("# 記録にない事実", StringComparison.Ordinal)) ? 1 : 0);
    }

    /// <summary>custos logs。</summary>
    public static async Task<int> LogsAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CliContext.Out(await context.Environment.AppLogsAsync(cancellationToken).ConfigureAwait(false));
        return 0;
    }

    /// <summary>custos call。</summary>
    public static async Task<int> CallAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var environment = context.Environment;
        var target = args.Arg(0, $"部品（{string.Join("、", environment.Components)}）");
        var method = args.Arg(1, "method");
        var parameters = args.Positional.Count > 2 ? JsonNode.Parse(args.Positional[2]) as JsonObject ?? [] : [];
        CliContext.OutJson(await environment.CallAsync(target, method, parameters, cancellationToken).ConfigureAwait(false));
        return 0;
    }

    /// <summary>custos results list。</summary>
    public static Task<int> ResultsListAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var run in context.Results.List())
        {
            CliContext.Out($"{run.Id}\t{run.Status}\t{run.StartedAt:yyyy-MM-dd HH:mm:ss}\tframework {run.FrameworkVersion}\tconfig {run.ConfigHash?[..12]}\tjudge {run.JudgeHash[..12]}");
        }

        return Task.FromResult(0);
    }

    /// <summary>custos results close --id &lt;ID,...&gt; --reason &lt;理由&gt;：running のまま残った実行に、理由を書いて aborted で封をする。</summary>
    public static Task<int> ResultsCloseAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var ids = (args.Get("id") ?? throw new CustosException("--id（閉じる実行の ID。カンマ区切り）を指定してください")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var reason = args.Get("reason") ?? throw new CustosException("--reason（閉じる理由）を指定してください");
        foreach (var id in ids)
        {
            var closed = context.Results.CloseStale(id, "aborted", reason);
            CliContext.Out(closed ? $"{id} を aborted として封をしました" : $"{id} は running ではないので、何もしませんでした");
        }

        return Task.FromResult(0);
    }

    /// <summary>custos results verify。</summary>
    public static Task<int> ResultsVerifyAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var problems = context.Results.Verify();
        if (problems.Count == 0)
        {
            CliContext.Out("結果の連鎖とハッシュは正しく、改ざんは見つかりませんでした");
            return Task.FromResult(0);
        }

        foreach (var problem in problems)
        {
            CliContext.Out("問題：" + problem);
        }

        return Task.FromResult(1);
    }

    /// <summary>設定の型（使わない警告を避けるため）。</summary>
    internal static StateKey? FindKey(ConfigSet config, string name) => config.State.Keys.GetValueOrDefault(name);
}
