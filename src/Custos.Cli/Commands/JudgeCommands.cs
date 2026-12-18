using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Judging;
using Custos.Core.Results;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Registry;
using Custos.Registry.Bugs;

namespace Custos.Cli.Commands;

/// <summary>段階1：機械判定のコマンド（設計書 第27.2節）。</summary>
public static class JudgeCommands
{
    /// <summary>判定器の名前（登録簿の found_by に使う）。</summary>
    private static string Finder(string tool) => $"custos-{tool}@{FrameworkInfo.Version}";

    /// <summary>custos judge：いまの状態を、汎用の判定と不変条件で判定する。--scenario を付けると、実行してから判定する。</summary>
    public static async Task<int> JudgeAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var run = context.Results.Begin("judge", context.Config.Hash, context.Config.FileHashes);
        var since = args.Number("since", 0);
        var scenario = args.Get("scenario") is { } file ? Scenario.Load(ResolveScenario(context, file)) : null;
        var findings = new List<Finding>();
        string? summary = null;
        if (!args.Flag("observation"))
        {
            var result = await judging.JudgeAsync(run, since, scenario, cancellationToken).ConfigureAwait(false);
            findings.AddRange(result.Findings);
            summary = result.Summary;
        }

        // 宣言なしで回る検査（設計書 第24.11節）。--observation なら、観測の記録だけに回す（シナリオがまだない導入の最初でも結果が出る）
        if (context.Adapter.Onboarding is { } onboarding)
        {
            var observations = args.Flag("observation") ? Custos.Core.Onboarding.Observation.LoadAll(context.Workspace.DataDir) : [];
            findings.AddRange(await onboarding.UndeclaredChecksAsync(run, observations, cancellationToken).ConfigureAwait(false));
        }

        return Finish(context, run, "judge", findings, summary, args.Flag("register"));
    }

    /// <summary>custos fuzz：イベントのファジング（第26.7節）。</summary>
    public static async Task<int> FuzzAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var run = context.Results.Begin("fuzz", context.Config.Hash, context.Config.FileHashes);
        await context.Environment.ResetAsync("initial", cancellationToken).ConfigureAwait(false);
        var findings = await judging.FuzzAsync(run, args.All("event"), (int)args.Number("rounds", 1), (int)args.Number("seed", 1), cancellationToken).ConfigureAwait(false);
        return Finish(context, run, "fuzz", findings, null, !args.Flag("no-register"));
    }

    /// <summary>custos probe phases：状態遷移と選択肢の検査（第25.4節）。</summary>
    public static async Task<int> PhasesAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var run = context.Results.Begin("probe-phases", context.Config.Hash, context.Config.FileHashes);
        var findings = await judging.PhasesAsync(run, cancellationToken).ConfigureAwait(false);
        return Finish(context, run, "phases", findings, null, !args.Flag("no-register"));
    }

    /// <summary>custos probe authority：宣言と実態のずれの検査（第15.4節）。</summary>
    public static async Task<int> AuthorityAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var run = context.Results.Begin("probe-authority", context.Config.Hash, context.Config.FileHashes);
        var findings = await judging.AuthorityAsync(run, cancellationToken).ConfigureAwait(false);
        return Finish(context, run, "authority", findings, null, !args.Flag("no-register"));
    }

    /// <summary>custos probe secrets：隠し情報と秘密の値、表示される入力、席の乗っ取りの検査（第25.5〜25.7節）。</summary>
    public static async Task<int> SecretsAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var run = context.Results.Begin("probe-secrets", context.Config.Hash, context.Config.FileHashes);
        var findings = new List<Finding>();
        findings.AddRange(await judging.SecretsAsync(run, cancellationToken).ConfigureAwait(false));
        var games = (int)args.Number("games", 0);
        if (games > 0)
        {
            findings.AddRange((await judging.BotPlayAsync(run, games, (int)args.Number("seed", 100), true, cancellationToken).ConfigureAwait(false)).Findings);
        }

        return Finish(context, run, "secrets", findings, null, !args.Flag("no-register"));
    }

    /// <summary>custos bot play：相手役のボットで対局を回し、判定する。</summary>
    public static async Task<int> BotPlayAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var run = context.Results.Begin("bot-play", context.Config.Hash, context.Config.FileHashes);
        var result = await judging.BotPlayAsync(run, (int)args.Number("games", 3), (int)args.Number("seed", 1), !args.Flag("no-reset"), cancellationToken).ConfigureAwait(false);
        return Finish(context, run, "bot", result.Findings, result.Summary, !args.Flag("no-register"));
    }

    /// <summary>custos stage1：段階1の機械判定をまとめて実行する（ボットの対局、ファジング、局面の検査、隠し情報となりすまし）。</summary>
    public static async Task<int> Stage1Async(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var judging = context.Judging;
        var environment = context.Environment;
        var run = context.Results.Begin("stage1", context.Config.Hash, context.Config.FileHashes);
        var findings = new List<Finding>();
        var sections = new StringBuilder();
        async Task Section(string name, Func<Task<IReadOnlyList<Finding>>> body)
        {
            CliContext.Log($"== {name}");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var found = await body().ConfigureAwait(false);
                findings.AddRange(found);
                sections.AppendLine(CultureInfo.InvariantCulture, $"- {name}：{found.Count(f => f.Category != "coverage")} 件（{watch.Elapsed.TotalSeconds:F0} 秒）");
            }
            catch (Exception e) when (e is CustosException or TimeoutException or IOException)
            {
                sections.AppendLine(CultureInfo.InvariantCulture, $"- {name}：実行できませんでした（{e.Message}）");
                findings.Add(Finding.Create("stage1", "section_failed", Severity.Low, 1, "coverage", $"{name}を実行できませんでした（未確認）：{e.Message}", null, [], name));
            }
        }

        await Section("ボットの対局と汎用の判定・不変条件", async () => (await judging.BotPlayAsync(run, (int)args.Number("games", 3), (int)args.Number("seed", 1), true, cancellationToken).ConfigureAwait(false)).Findings).ConfigureAwait(false);

        // ボットの対局の手のログを、参照モデル（あれば）で確かめる。後の検査はリセットして手のログを消すので、ここで行う（結果は候補＝段階2）
        await Section("参照モデルとの照合（候補）", async () => (await judging.ReferenceAsync(run, null, cancellationToken).ConfigureAwait(false)).Findings).ConfigureAwait(false);
        await Section("状態遷移と選択肢の検査", () => judging.PhasesAsync(run, cancellationToken)).ConfigureAwait(false);
        await Section("宣言と実態のずれの検査（サーバー権威）", () => judging.AuthorityAsync(run, cancellationToken)).ConfigureAwait(false);
        await Section("隠し情報となりすましの検査", () => judging.SecretsAsync(run, cancellationToken)).ConfigureAwait(false);
        await Section("イベントのファジング", async () =>
        {
            await environment.ResetAsync("initial", cancellationToken).ConfigureAwait(false);
            return await judging.FuzzAsync(run, [], (int)args.Number("rounds", 1), (int)args.Number("seed", 1), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        await Section("依存ライブラリと静的解析", () => Task.FromResult(judging.StaticChecks(run))).ConfigureAwait(false);
        if (context.Adapter.Onboarding is { } onboarding)
        {
            // 判定器が動かした通信（このセッションの記録）と、観測の記録に回す
            await Section("宣言なしで回る検査（資格情報の候補、越境、交差、構造）", () => onboarding.UndeclaredChecksAsync(run, Custos.Core.Onboarding.Observation.LoadAll(context.Workspace.DataDir), cancellationToken)).ConfigureAwait(false);
        }
        await environment.ResetAsync("initial", cancellationToken).ConfigureAwait(false);
        return Finish(context, run, "stage1", findings, sections.ToString(), !args.Flag("no-register"));
    }

    private static string ResolveScenario(CliContext context, string file) =>
        File.Exists(file) ? file : Path.Combine(context.Workspace.VerifyRepo, "scenarios", file);

    /// <summary>見つけたものを書き出し、登録簿に入れ、表示する。</summary>
    internal static int Finish(CliContext context, Run run, string tool, IReadOnlyList<Finding> findings, string? summary, bool register)
    {
        var grouped = Findings.Group(findings);
        run.WriteJson("findings.json", new JsonArray(grouped.Select(g => (JsonNode?)new JsonObject
        {
            ["count"] = g.Count,
            ["finding"] = JsonNode.Parse(Json.SerializeCompact(g.Finding)),
        }).ToArray()));
        // 宣言待ち（第24.11節）：登録簿に入れず、足りない宣言ごとに残す
        var pending = Findings.PendingDeclarations(findings);
        run.WriteJson("pending-declarations.json", new JsonArray(pending.Select(p => (JsonNode?)new JsonObject
        {
            ["declaration"] = p.Declaration,
            ["findings"] = p.Findings,
            ["examples"] = new JsonArray(p.Examples.Select(e => (JsonNode?)JsonValue.Create(e.Summary)).ToArray()),
        }).ToArray()));
        var registered = new JsonArray();
        if (register)
        {
            var paths = RegistryPaths.From(context.Workspace);
            var registry = BugRegistry.OpenAdmin(paths.RegistryDb);
            foreach (var (fingerprint, bugId, created) in FindingRegistrar.Register(registry, findings, Finder(tool)))
            {
                registered.Add(new JsonObject { ["fingerprint"] = fingerprint, ["bug"] = bugId, ["created"] = created });
            }

            run.WriteJson("registered.json", registered);
            RegistryExporter.Export(registry, paths.ExportDir);
        }

        var markdown = new StringBuilder();
        markdown.AppendLine(CultureInfo.InvariantCulture, $"# {tool}（{run.Id}）");
        markdown.AppendLine();
        if (summary != null)
        {
            markdown.AppendLine(summary);
            markdown.AppendLine();
        }

        var counts = Findings.CountBySeverity(findings.Where(f => f.Category != "coverage" && !f.IsPendingDeclaration));
        markdown.AppendLine(CultureInfo.InvariantCulture, $"見つけたもの：致命的 {counts.GetValueOrDefault(Severity.Critical)}、高 {counts.GetValueOrDefault(Severity.High)}、中 {counts.GetValueOrDefault(Severity.Medium)}、低 {counts.GetValueOrDefault(Severity.Low)}（未確認・網羅の不足 {findings.Count(f => f.Category == "coverage")} 件）");
        markdown.AppendLine();
        if (pending.Count > 0)
        {
            markdown.AppendLine(CultureInfo.InvariantCulture, $"宣言待ち（宣言がないことだけが原因の指摘。登録簿には入れない）：{pending.Sum(p => p.Findings)} 件、{pending.Count} 個の宣言");
            markdown.AppendLine();
            markdown.AppendLine("| 足りない宣言 | 指摘の数 |");
            markdown.AppendLine("|---|---|");
            foreach (var (declaration, number, _) in pending)
            {
                markdown.AppendLine(CultureInfo.InvariantCulture, $"| {declaration} | {number} |");
            }

            markdown.AppendLine();
        }

        markdown.AppendLine("| 重大度 | 段階 | 分類 | 内容 | 回数 | 登録簿 |");
        markdown.AppendLine("|---|---|---|---|---|---|");
        foreach (var (finding, count) in grouped.Where(g => !g.Finding.IsPendingDeclaration).OrderBy(g => g.Finding.Severity))
        {
            var bug = registered.OfType<JsonObject>().FirstOrDefault(r => r["fingerprint"]?.GetValue<string>() == finding.Fingerprint)?["bug"]?.GetValue<string>() ?? "-";
            markdown.AppendLine(CultureInfo.InvariantCulture, $"| {finding.Severity} | {finding.Stage} | {finding.Category} | {finding.Summary.Replace("|", "\\|", StringComparison.Ordinal)} | {count} | {bug} |");
        }

        run.WriteText("findings.md", markdown.ToString());
        var critical = counts.GetValueOrDefault(Severity.Critical) + counts.GetValueOrDefault(Severity.High);
        run.Seal(critical == 0 ? "passed" : "failed");
        CliContext.Out(markdown.ToString());
        CliContext.Log($"結果：{run.Dir}");
        return critical == 0 ? 0 : 1;
    }
}
