using System.Text;
using Custos.Core.Util;
using Custos.Verification.TestApi;

namespace Custos.Cli.Commands;

/// <summary>
/// custos testapi check：アプリの中の部品（テスト用API）の自己検査（docs/agents/adapter.md 第5.1節）。
/// 検証環境もドライバも使わないので、アプリに合うドライバがまだない段階でも回る。結果は custos の結果（testapi）に残す。
/// </summary>
public static class TestApiCommands
{
    /// <summary>
    /// custos testapi check --url &lt;管理用の口&gt; [--public-url &lt;テスト用ビルドの公開の口&gt;] [--prod-url &lt;本番用ビルドの公開の口&gt;] [--timeout-ms 15000] [--note <メモ>]。
    /// 全体が passed なら 0、failed なら 1、実行できない検査があれば（incomplete）3 を返す。
    /// </summary>
    public static async Task<int> CheckAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var management = ParseUrl(args.Get("url") ?? throw new CustosException("--url（テスト用ビルドの管理用の口。例：http://127.0.0.1:3999）を指定してください"), "--url");
        var publicUrl = args.Get("public-url") is { } p ? ParseUrl(p, "--public-url") : null;
        var production = args.Get("prod-url") is { } q ? ParseUrl(q, "--prod-url") : null;
        var timeout = TimeSpan.FromMilliseconds(args.Number("timeout-ms", 15000));

        // 設定が読めれば、その版を結果に付ける（読めなくても回す：設定を書く前に確かめられるように）
        string? configHash = null;
        IReadOnlyDictionary<string, string>? fileHashes = null;
        if (context.ConfigResult.Config is { } config)
        {
            configHash = config.Hash;
            fileHashes = config.FileHashes;
        }

        var labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["url"] = management.ToString() };
        if (publicUrl != null)
        {
            labels["public_url"] = publicUrl.ToString();
        }

        if (production != null)
        {
            labels["prod_url"] = production.ToString();
        }

        if (args.Get("note") is { Length: > 0 } note)
        {
            labels["note"] = note;
        }

        var run = context.Results.Begin("testapi", configHash, fileHashes, labels);
        using var http = new HttpClient { Timeout = timeout };
        var checker = new TestApiChecker(http, management, publicUrl, production, CliContext.Log);
        var items = await checker.RunAsync(cancellationToken).ConfigureAwait(false);
        var overall = TestApiChecker.Overall(items);
        run.WriteJson("testapi.json", new { overall, items = items.Select(i => new { i.Id, i.Title, i.Status, i.Detail }) });
        foreach (var item in items)
        {
            foreach (var exchange in item.Exchanges)
            {
                run.AppendJsonLine("exchanges.jsonl", new { item = item.Id, exchange.Method, url = exchange.Url.ToString(), request_body = exchange.RequestBody, exchange.Status, response_body = exchange.ResponseBody, exchange.ElapsedMs, exchange.Error });
            }
        }

        run.WriteText("testapi.md", Markdown(items, overall, management, publicUrl, production));
        run.Seal(overall);
        CliContext.Out(Table(items));
        CliContext.Out($"全体：{overall}（結果：{run.Dir}）");
        return overall switch
        {
            "passed" => 0,
            "failed" => 1,
            _ => 3,
        };
    }

    private static Uri ParseUrl(string text, string option) =>
        Uri.TryCreate(text, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps)
            ? url
            : throw new CustosException($"{option} は http:// か https:// の URL で指定してください：{text}");

    private static string Table(IReadOnlyList<TestApiItem> items)
    {
        var text = new StringBuilder();
        foreach (var item in items)
        {
            text.Append(item.Id).Append('\t').Append(item.Status).Append('\t').Append(item.Title).Append('\t').Append(item.Detail).Append('\n');
        }

        return text.ToString().TrimEnd('\n');
    }

    private static string Markdown(IReadOnlyList<TestApiItem> items, string overall, Uri management, Uri? publicUrl, Uri? production)
    {
        var text = new StringBuilder();
        text.Append("# テスト用API の自己検査（docs/agents/adapter.md 第5.1節）\n\n");
        text.Append("- 管理用の口：").Append(management).Append('\n');
        text.Append("- テスト用ビルドの公開の口：").Append(publicUrl?.ToString() ?? "なし").Append('\n');
        text.Append("- 本番用ビルドの公開の口：").Append(production?.ToString() ?? "なし").Append('\n');
        text.Append("- 全体：**").Append(overall).Append("**\n\n");
        text.Append("| 検査 | 結果 | 内容 | 根拠 |\n|---|---|---|---|\n");
        foreach (var item in items)
        {
            text.Append("| ").Append(item.Id).Append(" | ").Append(item.Status).Append(" | ").Append(item.Title).Append(" | ").Append(item.Detail.Replace("|", "\\|", StringComparison.Ordinal)).Append(" |\n");
        }

        text.Append("\n送った要求と返った応答は exchanges.jsonl にある。\n");
        return text.ToString();
    }
}
