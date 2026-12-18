using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Onboarding;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>最初の繋ぎ込みを軽くするコマンド（設計書 第24.10〜24.13節、作業指示書 タスク5、6、8、9）。</summary>
public static class OnboardingCommands
{
    /// <summary>custos observe --driver human|clicker|ai [--minutes N] [--seed N] [--steps N]。</summary>
    public static async Task<int> ObserveAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var driver = args.Get("driver") ?? "clicker";
        var onboarding = context.Onboarding;
        _ = context.Running;
        var minutes = args.Number("minutes", driver == "human" ? 10 : 5);
        Observation observation;
        switch (driver)
        {
            case "clicker":
                observation = await onboarding.ObserveClickerAsync(args.Number("seed", 1), TimeSpan.FromMinutes(minutes), (int)args.Number("steps", 300), cancellationToken).ConfigureAwait(false);
                break;
            case "human":
                // 始める前と終わった後に、外部へ通信できないこと（E-2）を確かめる
                await ConformanceCommands.CheckItemsAsync(context, ["E-2"], "観測の前", cancellationToken).ConfigureAwait(false);
                observation = await onboarding.ObserveHumanAsync(async (url, ct) =>
                {
                    CliContext.Out($"ブラウザで {url} を開いて遊んでください（{minutes} 分で終わります。早く終えるときは Enter）。公開しているのは記録用のプロキシだけで、ホストの 127.0.0.1 からしか届きません");
                    var wait = Task.Delay(TimeSpan.FromMinutes(minutes), ct);
                    var enter = Task.Run(() => Console.In.ReadLine(), ct);
                    await Task.WhenAny(wait, enter).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
                await ConformanceCommands.CheckItemsAsync(context, ["E-2"], "観測の後", cancellationToken).ConfigureAwait(false);
                break;
            case "ai":
                observation = await ConfigAuthorCommands.PlayAsync(context, args, TimeSpan.FromMinutes(minutes), cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new CustosException("--driver は human、clicker、ai のどれかにしてください");
        }

        CliContext.Out($"観測 {observation.Id}（{observation.Driver}）：記録 seq {observation.FromSeq}〜{observation.ToSeq}、操作 {observation.Actions} 回{(observation.Note != null ? "。" + observation.Note : string.Empty)}");
        CliContext.Out(onboarding.Summarize(observation));
        CliContext.Out("次は custos draft で、観測から下書きを作ってください（設計書 第24.10節）");
        return 0;
    }

    /// <summary>custos draft [--sessions &lt;観測の ID,...&gt;]：観測の記録と DB のスキーマから、下書きを drafts/ に作る。</summary>
    public static async Task<int> DraftAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var onboarding = context.Onboarding;
        var wanted = (args.Get("sessions") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var observations = Observation.LoadAll(context.Workspace.DataDir).Where(o => wanted.Count == 0 || wanted.Contains(o.Id)).ToList();
        if (observations.Count == 0)
        {
            throw new CustosException("観測がありません（custos observe を先に実行してください）");
        }

        var messages = observations.SelectMany(onboarding.Messages).ToList();
        var schema = await onboarding.SchemaAsync(cancellationToken).ConfigureAwait(false);
        var (columns, sequences) = schema != null ? await onboarding.DbStatsAsync(schema, cancellationToken).ConfigureAwait(false) : ([], []);
        var verify = context.Workspace.VerifyRepo;
        var scenarios = Path.Combine(verify, "scenarios");
        var existing = Directory.Exists(scenarios) ? Directory.GetFiles(scenarios, "*.yaml", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(scenarios, f).Replace('\\', '/')).ToList() : [];
        var output = DraftBuilder.Build(new DraftInput(messages, schema, context.Config, observations.Select(o => o.Id).ToList(), existing, columns, sequences));
        var (index, added, removed) = DraftIndex.Carry(DraftIndex.Load(verify), output.Index);
        foreach (var file in output.Files)
        {
            var path = Path.Combine(verify, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? verify);
            await File.WriteAllTextAsync(path, file.Content, cancellationToken).ConfigureAwait(false);
        }

        index.Save(verify);
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"下書きを作りました：{DraftIndex.PathIn(verify)}（観測 {observations.Count} 件、通信 {messages.Count} 件）");
        text.AppendLine(CultureInfo.InvariantCulture, $"- 項目：{index.Items.Count}（未処理 {index.Items.Count(i => i.Status == DraftStatus.Pending)}、人間が決める {index.Items.Count(i => i.Status == DraftStatus.Decide)}、採用 {index.Items.Count(i => i.Status == DraftStatus.Accepted)}、不採用 {index.Items.Count(i => i.Status == DraftStatus.Rejected)}）");
        text.AppendLine(CultureInfo.InvariantCulture, $"- 向き：厳しくする {index.Items.Count(i => i.Direction == DraftDirection.Tighten)}、変えない {index.Items.Count(i => i.Direction == DraftDirection.Neutral)}、緩める {index.Items.Count(i => i.Direction == DraftDirection.Loosen)}（緩める項目は理由を書いて承認する）");
        text.AppendLine(CultureInfo.InvariantCulture, $"- 前回から：増えた {added.Count}、消えた（未処理だったもの）{removed.Count}");
        foreach (var note in output.Notes)
        {
            text.AppendLine("- " + note);
        }

        text.AppendLine("一覧は custos draft list、証拠は custos draft show <ID>、取り込みは custos draft accept <ID>...");
        CliContext.Out(text.ToString());
        return 0;
    }

    /// <summary>custos draft list [--pending] [--direction loosen|tighten|neutral]。</summary>
    public static Task<int> DraftListAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var index = DraftIndex.Load(context.Workspace.VerifyRepo);
        var direction = args.Get("direction");
        var items = index.Items.Where(i => !args.Flag("pending") || i.Status is DraftStatus.Pending or DraftStatus.Decide)
            .Where(i => direction == null || i.Direction.ToString().Equals(direction, StringComparison.OrdinalIgnoreCase)).ToList();
        var text = new StringBuilder();
        text.AppendLine("| ID | 状態 | 向き | 書き先 | 内容 | 根拠 |");
        text.AppendLine("|---|---|---|---|---|---|");
        foreach (var item in items)
        {
            var basis = string.Join("、", item.Basis) + (item.WithoutRulesBasis ? "（ルールの説明に根拠なし）" : string.Empty);
            text.AppendLine(CultureInfo.InvariantCulture, $"| {item.Id} | {StatusText(item.Status)} | {DirectionText(item.Direction)} | {item.File} {item.Path} | {item.Summary.Replace("|", "\\|", StringComparison.Ordinal)} | {basis} |");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"{items.Count} 件（全体 {index.Items.Count} 件、未処理 {index.Unprocessed} 件）");
        CliContext.Out(text.ToString());
        return Task.FromResult(0);
    }

    /// <summary>custos draft show &lt;ID&gt;：項目と、その証拠の通信（秘密の値は伏せる）。</summary>
    public static Task<int> DraftShowAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var index = DraftIndex.Load(context.Workspace.VerifyRepo);
        var id = args.Arg(0, "下書きの ID");
        var item = index.Items.FirstOrDefault(i => i.Id == id) ?? throw new CustosException("下書きにない ID です：" + id);
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"{item.Id}（{StatusText(item.Status)}、{DirectionText(item.Direction)}）：{item.Summary}");
        text.AppendLine(CultureInfo.InvariantCulture, $"書き先：{item.File} の {item.Path}");
        text.AppendLine(CultureInfo.InvariantCulture, $"値：{item.Value}");
        text.AppendLine(CultureInfo.InvariantCulture, $"根拠：{string.Join("、", item.Basis)}（{Certainty.Text(item.Certainty)}）{(item.WithoutRulesBasis ? "。ルールの説明に根拠がない（コードか観測だけ）" : string.Empty)}");
        if (item.Requires.Count > 0)
        {
            text.AppendLine("一緒に取り込むもの：" + string.Join("、", item.Requires));
        }

        if (item.Reason != null)
        {
            text.AppendLine("理由：" + item.Reason);
        }

        var seqs = item.Evidence.Where(e => e.StartsWith("seq:", StringComparison.Ordinal)).Select(e => long.Parse(e[4..], CultureInfo.InvariantCulture)).ToHashSet();
        if (seqs.Count > 0 && context.Adapter.Onboarding is { } onboarding)
        {
            text.AppendLine("証拠の通信（秘密の値は伏せる）：");
            foreach (var observation in Observation.LoadAll(context.Workspace.DataDir).Where(o => index.Sessions.Contains(o.Id)))
            {
                foreach (var message in onboarding.Messages(observation).Where(m => seqs.Contains(m.Seq)))
                {
                    text.AppendLine(CultureInfo.InvariantCulture, $"  seq {message.Seq} {message.Dir} {message.Kind} {message.Event} 相手 {Short(message.Party)}：{Mask(message.Payload)}");
                }
            }
        }
        else
        {
            text.AppendLine("証拠：" + string.Join("、", item.Evidence));
        }

        CliContext.Out(text.ToString());
        return Task.FromResult(0);
    }

    /// <summary>custos draft accept &lt;ID&gt;... [--reason &lt;理由&gt;]：下書きを config/ と scenarios/ に書き足す（コミットはしない）。</summary>
    public static Task<int> DraftAcceptAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var verify = context.Workspace.VerifyRepo;
        var index = DraftIndex.Load(verify);
        var ids = Ids(args, index);
        var byId = index.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var chosen = new List<DraftItem>();
        void Add(string id)
        {
            if (!byId.TryGetValue(id, out var item))
            {
                throw new CustosException("下書きにない ID です：" + id);
            }

            foreach (var required in item.Requires)
            {
                if (byId.TryGetValue(required, out var dependency) && dependency.Status == DraftStatus.Pending && chosen.All(c => c.Id != required))
                {
                    Add(required);
                }
            }

            if (item.Status == DraftStatus.Accepted)
            {
                return;
            }

            if (chosen.All(c => c.Id != id))
            {
                chosen.Add(item);
            }
        }

        foreach (var id in ids)
        {
            Add(id);
        }

        if (chosen.Count == 0)
        {
            CliContext.Out("取り込むものはありません（すべて採用済み）");
            return Task.FromResult(0);
        }

        var reason = args.Get("reason");
        var loosen = chosen.Where(i => i.Direction == DraftDirection.Loosen).ToList();
        if (loosen.Count > 0 && string.IsNullOrWhiteSpace(reason))
        {
            throw new CustosException($"緩める向きの項目があります（{string.Join("、", loosen.Select(i => i.Id))}）。--reason に理由を書いてください（間違えると見逃しになる。設計書 第24.13節）");
        }

        var touched = DraftApplier.Apply(verify, chosen, ConfigLoader.GeneratedDir(context.Workspace.DataDir));
        var by = GitUser(verify);
        DraftApplier.Record(verify, loosen.SelectMany(i => ConfigFacts.Expected(i).Keys.Select(f => new Approval(i.Id, f, "loosen", reason ?? string.Empty, by, DateTimeOffset.UtcNow))));
        var accepted = chosen.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        (index with { Items = index.Items.Select(i => accepted.Contains(i.Id) ? i with { Status = DraftStatus.Accepted, Reason = reason } : i).ToList() }).Save(verify);
        CliContext.Out($"{chosen.Count} 項目を取り込みました（{string.Join("、", touched)}）。緩める項目 {loosen.Count} 件の承認を approvals.jsonl に記録しました");
        CliContext.Out("コミットはしていません。中身を確かめてから、検証用リポジトリで git commit してください");
        return Task.FromResult(0);
    }

    /// <summary>custos draft reject &lt;ID&gt;... --reason &lt;理由&gt;。</summary>
    public static Task<int> DraftRejectAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var verify = context.Workspace.VerifyRepo;
        var index = DraftIndex.Load(verify);
        var reason = args.Get("reason") ?? throw new CustosException("--reason に、採らない理由を書いてください");
        var ids = Ids(args, index).ToHashSet(StringComparer.Ordinal);
        var unknown = ids.Where(id => index.Items.All(i => i.Id != id)).ToList();
        if (unknown.Count > 0)
        {
            throw new CustosException("下書きにない ID です：" + string.Join("、", unknown));
        }

        (index with { Items = index.Items.Select(i => ids.Contains(i.Id) && i.Status != DraftStatus.Accepted ? i with { Status = DraftStatus.Rejected, Reason = reason } : i).ToList() }).Save(verify);
        CliContext.Out($"{ids.Count} 項目を採らないことにしました");
        return Task.FromResult(0);
    }

    /// <summary>
    /// custos config diff [--base &lt;ref&gt;]：検証用リポジトリの git の版（既定 HEAD）と作業中のファイルの間で、設定の意味の差分を、
    /// 緩める、厳しくする、変えないに分けて表示する。緩める差分に承認の記録がなければ警告する（設計書 第24.13節）。
    /// </summary>
    public static async Task<int> ConfigDiffAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var verify = context.Workspace.VerifyRepo;
        var reference = args.Get("base") ?? "HEAD";
        var temp = Path.Combine(Path.GetTempPath(), "custos-config-base-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (var file in ConfigLoader.KnownFiles)
            {
                var show = await ProcessRunner.RunAsync("git", ["-C", verify, "show", $"{reference}:config/{file}"], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false);
                if (show.Succeeded)
                {
                    await File.WriteAllTextAsync(Path.Combine(temp, file), show.StandardOutput, cancellationToken).ConfigureAwait(false);
                }
            }

            var generated = ConfigLoader.GeneratedDir(context.Workspace.DataDir);
            var baseConfig = ConfigLoader.Load(temp, generated);
            if (baseConfig.Config == null)
            {
                throw new CustosException($"{reference} の設定を読めません：" + string.Join("; ", baseConfig.FormatErrors.Take(3)));
            }

            var changes = ConfigFacts.Diff(ConfigFacts.From(baseConfig.Config), ConfigFacts.From(context.Config));
            var approvals = DraftApplier.Approvals(verify).Select(a => a.Fact).ToHashSet(StringComparer.Ordinal);
            var text = new StringBuilder();
            text.AppendLine(CultureInfo.InvariantCulture, $"設定の意味の差分（{reference} → 作業中のファイル）：{changes.Count} 件");
            var unapproved = 0;
            foreach (var group in changes.GroupBy(c => c.Direction).OrderByDescending(g => g.Key))
            {
                text.AppendLine();
                text.AppendLine(CultureInfo.InvariantCulture, $"## {DirectionText(group.Key)}（{group.Count()} 件）");
                foreach (var change in group)
                {
                    var warn = change.Direction == DraftDirection.Loosen && !approvals.Contains(change.Fact);
                    unapproved += warn ? 1 : 0;
                    text.AppendLine(CultureInfo.InvariantCulture, $"- {change.Fact}：{change.Old ?? "なし"} → {change.New ?? "なし"}（{change.Reason}）{(warn ? "　**承認の記録がない**" : string.Empty)}");
                }
            }

            if (unapproved > 0)
            {
                text.AppendLine();
                text.AppendLine(CultureInfo.InvariantCulture, $"警告：緩める変更 {unapproved} 件に承認の記録（approvals.jsonl）がありません。理由を書いて承認してください（custos draft accept --reason、または approvals.jsonl に追記）");
            }

            CliContext.Out(text.ToString());
            return unapproved > 0 ? 1 : 0;
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    /// <summary>
    /// custos next [--top N]：いまの検査の結果から、次に書くと効果の大きい宣言を順に示す（設計書 第24.11節「次に書くもの」）。
    /// 1. 資格情報の候補とその可視性 2. 宣言待ちの多い路と入力 3. 下書きの未処理 4. 局面の宣言がない入力 5. 不変条件のない重要な状態。
    /// </summary>
    public static Task<int> NextAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var rows = NextDeclarations.Compute(context.Config, context.Workspace.VerifyRepo, context.Workspace.ResultsDir);
        var top = (int)args.Number("top", 10);
        var text = new StringBuilder();
        text.AppendLine("| 順 | 書くもの | 書き先 | 書き方の例 | 解消する宣言待ち | 証拠 |");
        text.AppendLine("|---|---|---|---|---|---|");
        var n = 0;
        foreach (var row in rows.Take(top))
        {
            n++;
            text.AppendLine(CultureInfo.InvariantCulture, $"| {n} | {row.What.Replace("|", "\\|", StringComparison.Ordinal)} | {row.File} | `{row.Example.Replace("|", "\\|", StringComparison.Ordinal)}` | {row.Resolves} | {row.Evidence} |");
        }

        if (rows.Count == 0)
        {
            text.AppendLine("（次に書くものはありません。宣言待ちと下書きの未処理がない）");
        }

        CliContext.Out(text.ToString());
        return Task.FromResult(0);
    }

    private static List<string> Ids(CliArgs args, DraftIndex index)
    {
        var ids = new List<string>();
        for (var i = 0; ; i++)
        {
            try
            {
                ids.Add(args.Arg(i, "ID"));
            }
            catch (CustosException)
            {
                break;
            }
        }

        if (ids.Count == 1 && ids[0] == "all")
        {
            return index.Items.Where(i => i.Status == DraftStatus.Pending).Select(i => i.Id).ToList();
        }

        if (ids.Count == 0)
        {
            throw new CustosException("下書きの ID を指定してください（custos draft list で一覧。未処理をすべて取り込むなら all）");
        }

        return ids;
    }

    private static string GitUser(string repo)
    {
        try
        {
            var result = ProcessRunner.RunAsync("git", ["-C", repo, "config", "user.name"], timeout: TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            return result.Succeeded && result.StandardOutput.Trim().Length > 0 ? result.StandardOutput.Trim() : Environment.UserName;
        }
        catch (CustosException)
        {
            return Environment.UserName;
        }
    }

    private static string Short(string party) => party.Length > 6 ? party[..6] + "…" : party;

    /// <summary>秘密の値を伏せる（8文字以上の文字列は、先頭の2文字と長さだけ）。</summary>
    private static string Mask(JsonNode? node) => node switch
    {
        JsonObject o => "{ " + string.Join(", ", o.Select(p => $"{p.Key}: {Mask(p.Value)}")) + " }",
        JsonArray a => "[" + string.Join(", ", a.Select(Mask)) + "]",
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length >= MessageAnalysis.MinStringLength ? $"\"{s[..2]}…（{s.Length} 文字）\"" : $"\"{s}\"",
        JsonValue v => v.ToJsonString(),
        _ => "null",
    };

    internal static string StatusText(DraftStatus status) => status switch
    {
        DraftStatus.Pending => "未処理",
        DraftStatus.Accepted => "採用",
        DraftStatus.Rejected => "不採用",
        _ => "人間が決める",
    };

    internal static string DirectionText(DraftDirection direction) => direction switch
    {
        DraftDirection.Tighten => "厳しくする",
        DraftDirection.Neutral => "変えない",
        _ => "緩める",
    };
}
