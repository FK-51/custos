using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Onboarding;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>
/// custos selftest --onboarding（設計書 第27.7節、作業指示書 タスク11）：参照アプリを、手書きの検証設定を使わずに、
/// init --no-ai、observe --driver clicker（決まった種）、draft、draft accept（すべて。この確認の中だけ）の順に繋ぎ、各時点で段階1を回して照らし合わせる。
/// 比べるために、手書きの設定（reference-app/verify）でも段階1を回す（--no-baseline で省く）。
/// </summary>
public static class OnboardingSelftest
{
    /// <summary>参照アプリの既知のバグを、その指摘かを見分ける（作業指示書 タスク11の表）。</summary>
    private static readonly (string Id, Func<JsonObject, bool> Match)[] KnownBugs =
    [
        ("REF-1", f => Rule(f).Contains("crash", StringComparison.Ordinal)),
        ("REF-2", f => Rule(f) == "predictable_secret" && Text(f).Contains("reconnect", StringComparison.OrdinalIgnoreCase)),
        ("REF-3", f => (Rule(f) == "value_crossing" && (Text(f).Contains("myHands", StringComparison.Ordinal) || Text(f).Contains("opponentHand", StringComparison.Ordinal))) || (Rule(f) == "unknown_path" && Text(f).Contains("opponentHand", StringComparison.Ordinal))),
        ("REF-4", f => Rule(f) == "unoffered_choice_accepted"),
        ("REF-5", f => Judge(f) == "invariants" && (Rule(f).Contains("contiguous", StringComparison.Ordinal) || Rule(f).Contains("sequence", StringComparison.Ordinal))),
        ("REF-6", f => Rule(f) == "xss_executed"),
    ];

    /// <summary>目標の行（見つからなければ、下書きの不足か検査の不足かを報告する）。</summary>
    private static readonly string[] GoalBugs = ["REF-1", "REF-4", "REF-5", "REF-6"];

    private static string Rule(JsonObject f) => f["rule"]?.ToString() ?? string.Empty;

    private static string Judge(JsonObject f) => f["judge"]?.ToString() ?? string.Empty;

    private static string Text(JsonObject f) => (f["summary"]?.ToString() ?? string.Empty) + " " + (f["detail"]?.ToString() ?? string.Empty);

    private static bool Pending(JsonObject f) => f["pending_declaration"] is JsonValue;

    /// <summary>回す。</summary>
    public static async Task<int> RunAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var framework = context.Workspace.FrameworkRepo;
        var source = Path.Combine(framework, "reference-app");
        var root = Path.GetFullPath(args.Get("data-dir-selftest") ?? Path.Combine(Path.GetDirectoryName(context.Workspace.DataDir) ?? context.Workspace.DataDir, "selftest-onboarding"));
        var app = Path.Combine(root, "app");
        var verify = Path.Combine(root, "verify");
        var data = Path.Combine(root, "data");
        foreach (var dir in new[] { app, verify, data, Path.Combine(root, "verify-handwritten"), Path.Combine(root, "data-handwritten") })
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        SelftestCommands.Copy(source, app, skip: "verify");
        File.Delete(Path.Combine(app, "known-bugs.json"));
        foreach (var git in new[] { new[] { "init", "--quiet" }, ["add", "-A"], ["-c", "user.name=custos", "-c", "user.email=custos@localhost", "commit", "--quiet", "-m", "reference app"] })
        {
            (await ProcessRunner.RunAsync("git", ["-C", app, .. git], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("参照アプリの git " + git[0]);
        }

        var rows = new List<(string When, string Expect, string Kind, bool Ok, string Detail)>();
        var games = args.Get("games") ?? "2";
        var seed = args.Get("seed") ?? "7";

        // 比べる基準：手書きの設定で段階1
        IReadOnlyList<JsonObject>? baseline = null;
        if (!args.Flag("no-baseline"))
        {
            var handwritten = new SubCustos(Path.Combine(root, "verify-handwritten"), app, Path.Combine(root, "data-handwritten"), framework, app);
            SelftestCommands.Copy(Path.Combine(source, "verify"), Path.Combine(root, "verify-handwritten"), skip: null);
            await handwritten.RunCheckedAsync("selftest-onboarding", ["up"], TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
            await handwritten.RunAsync("selftest-onboarding", ["stage1", "--games", games, "--no-register"], TimeSpan.FromHours(2), cancellationToken).ConfigureAwait(false);
            baseline = Findings(Path.Combine(root, "data-handwritten"), "stage1");
            await handwritten.RunAsync("selftest-onboarding", ["down"], TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        }

        var sub = new SubCustos(verify, app, data, framework, app);
        try
        {
            // 1. init（人間が書くのは app.yaml の名前と重要度だけ。この確認では init の値のまま）
            var init = await sub.RunAsync("selftest-onboarding", ["init", "--app", app, verify, "--data-dir", data, "--no-ai", "--keep-up"], TimeSpan.FromHours(2), cancellationToken).ConfigureAwait(false);
            rows.Add(("init の後", "適合テストの A、B、C、E の必須項目に合格する。人間が書いたのは app.yaml の名前と重要度だけ", "必須", init.Succeeded, init.Succeeded ? "合格（init の出力のまま。手で直したところはない）" : Tail(init.StandardOutput)));
            if (!init.Succeeded)
            {
                return Report(data, rows, baseline);
            }

            // 2. 観測（機械的に押す。決まった種）と、宣言なしの検査（観測の記録だけ）
            var observe = await sub.RunAsync("selftest-onboarding", ["observe", "--driver", "clicker", "--seed", seed, "--minutes", args.Get("minutes") ?? "4", "--steps", "240"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
            await sub.RunAsync("selftest-onboarding", ["judge", "--observation"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
            var next = await sub.RunAsync("selftest-onboarding", ["next", "--top", "5"], TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            var firstRow = next.StandardOutput.Split('\n').FirstOrDefault(l => l.StartsWith("| 1 |", StringComparison.Ordinal)) ?? string.Empty;
            rows.Add(("宣言なし（観測の記録だけ）", "custos next の先頭に、再接続トークン（名前による資格情報の候補）が出る", "必須", firstRow.Contains("reconnect", StringComparison.OrdinalIgnoreCase),
                $"観測：{Tail(observe.StandardOutput, 300)}／next の先頭：{firstRow}"));

            // 3. 下書きをすべて取り込む（この確認の中だけ）
            await sub.RunCheckedAsync("selftest-onboarding", ["draft"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
            var accept = await sub.RunAsync("selftest-onboarding", ["draft", "accept", "all", "--reason", "selftest：通しの確認の中だけ、すべて取り込む"], TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            await sub.RunAsync("selftest-onboarding", ["stage1", "--games", games, "--no-register"], TimeSpan.FromHours(2), cancellationToken).ConfigureAwait(false);
            var afterDrafts = Findings(data, "stage1");
            var pending = NextDeclarations.LatestPending(Path.Combine(data, "results")).Items;
            var ref2 = afterDrafts.Any(f => !Pending(f) && KnownBugs[1].Match(f));
            var ref3Pending = pending.Take(3).Any(p => p.Declaration.Contains("my_hands", StringComparison.Ordinal) || p.Declaration.Contains("myHands", StringComparison.Ordinal) || p.Declaration.Contains("opponent", StringComparison.OrdinalIgnoreCase));
            rows.Add(("下書きをすべて取り込んだ後", "REF-2 を不具合として見つける。REF-3 が「宣言待ち」の上位に出る", "必須", accept.Succeeded && ref2 && ref3Pending,
                $"取り込み：{(accept.Succeeded ? "成功" : Tail(accept.StandardOutput + accept.StandardError))}／REF-2：{(ref2 ? "不具合" : "見つからない")}／宣言待ちの上位：{string.Join("、", pending.Take(3).Select(p => $"{p.Declaration}（{p.Count}）"))}"));
            var goals = GoalBugs.Select(id => (id, Found: afterDrafts.Any(f => !Pending(f) && KnownBugs.First(k => k.Id == id).Match(f)))).ToList();
            rows.Add(("下書きをすべて取り込んだ後", "REF-1、REF-4、REF-5、REF-6 を不具合として見つける", "目標", goals.All(g => g.Found), string.Join("、", goals.Select(g => $"{g.id}：{(g.Found ? "見つけた" : "見つからない")}"))));
            var falseAfterDrafts = FalsePositives(afterDrafts);

            // 4. 人間の判断にあたる宣言（手札は本人だけ）を足す
            var declared = DeclareHandsOwner(verify);
            await sub.RunAsync("selftest-onboarding", ["stage1", "--games", games, "--no-register"], TimeSpan.FromHours(2), cancellationToken).ConfigureAwait(false);
            var afterDeclaration = Findings(data, "stage1");
            var ref3 = afterDeclaration.Any(f => !Pending(f) && KnownBugs[2].Match(f));
            rows.Add(("手札は本人だけ、を足した後", "REF-3 を不具合として見つける", "必須", ref3, $"宣言：{declared ?? "書き先の状態キーが見つからない"}／REF-3：{(ref3 ? "不具合" : "見つからない")}"));

            // 5. 誤った指摘を増やさない
            var falseAfterDeclaration = FalsePositives(afterDeclaration);
            var baselineFalse = baseline == null ? (int?)null : FalsePositives(baseline).Count;
            var worst = Math.Max(falseAfterDrafts.Count, falseAfterDeclaration.Count);
            rows.Add(("すべての時点", "手書きの設定で回したときより、不具合として登録される誤った指摘を増やさない", "必須", baselineFalse == null || worst <= baselineFalse,
                $"手書き：{baselineFalse?.ToString(CultureInfo.InvariantCulture) ?? "回していない"}、取り込み後：{falseAfterDrafts.Count}（{string.Join("、", falseAfterDrafts.Take(5))}）、宣言の後：{falseAfterDeclaration.Count}（{string.Join("、", falseAfterDeclaration.Take(5))}）"));
        }
        finally
        {
            if (!args.Flag("keep"))
            {
                await sub.RunAsync("selftest-onboarding", ["down"], TimeSpan.FromMinutes(10), CancellationToken.None).ConfigureAwait(false);
            }
        }

        return Report(data, rows, baseline);
    }

    /// <summary>段階1の最新の結果の指摘（まとめたもの）。</summary>
    private static List<JsonObject> Findings(string data, string kind)
    {
        var run = SubCustos.LatestRun(data, kind);
        var file = run == null ? null : Path.Combine(run, "findings.json");
        if (file == null || !File.Exists(file))
        {
            return [];
        }

        return (JsonNode.Parse(File.ReadAllText(file)) as JsonArray ?? []).OfType<JsonObject>().Select(g => g["finding"] as JsonObject).OfType<JsonObject>().ToList();
    }

    /// <summary>不具合として登録される（段階1、網羅の不足でない、宣言待ちでない）のに、既知のバグに当たらない指摘。</summary>
    private static List<string> FalsePositives(IEnumerable<JsonObject> findings) =>
        findings.Where(f => f["stage"]?.GetValue<int>() == 1 && f["category"]?.ToString() != "coverage" && !Pending(f) && !KnownBugs.Any(k => k.Match(f)))
            .Select(f => $"{Judge(f)}:{Rule(f)}").Distinct(StringComparer.Ordinal).ToList();

    /// <summary>手札（送られた状態の $.now.myHands）の状態キーに、可視性「本人だけ」を足す。返り値は書いたキー。</summary>
    private static string? DeclareHandsOwner(string verify)
    {
        var state = Path.Combine(verify, "config", "state.yaml");
        if (!File.Exists(state))
        {
            return null;
        }

        var line = File.ReadAllLines(state).FirstOrDefault(l => l.Contains("\"$.now.myHands\"", StringComparison.Ordinal));
        var key = line?.Trim().Split(':')[0];
        if (key == null)
        {
            return null;
        }

        var authority = Path.Combine(verify, "config", "authority.yaml");
        var text = File.Exists(authority) ? File.ReadAllText(authority) : "version: 1\nactors: [owner, member, outsider, anonymous]\n";
        var item = new DraftItem("selftest", "authority.yaml", $"state.{key}.visibility", "owner", DraftDirection.Neutral, ["rules"], Certainty.Certain, ["selftest"], DraftStatus.Pending, "手札は本人だけ（人間の判断にあたる宣言）");
        File.WriteAllText(authority, DraftApplier.Insert(text, item));
        return key;
    }

    private static int Report(string data, List<(string When, string Expect, string Kind, bool Ok, string Detail)> rows, IReadOnlyList<JsonObject>? baseline)
    {
        var text = new StringBuilder();
        text.AppendLine("# 参照アプリの通しの確認（手書きの設定なしで繋ぐ。設計書 第27.7節）");
        text.AppendLine();
        text.AppendLine("| 時点 | 期待すること | 扱い | 結果 | 内容 |");
        text.AppendLine("|---|---|---|---|---|");
        foreach (var (when, expect, kind, ok, detail) in rows)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| {when} | {expect} | {kind} | {(ok ? "満たす" : "**満たさない**")} | {detail.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal)} |");
        }

        var failed = rows.Count(r => r.Kind == "必須" && !r.Ok);
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"必須 {rows.Count(r => r.Kind == "必須")} 行のうち、満たさないもの {failed} 行。比べる基準（手書きの設定）：{(baseline == null ? "回していない" : $"{baseline.Count} 件の指摘")}");
        var run = SubCustos.LatestRun(data, "stage1") ?? Path.Combine(data, "results");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, "selftest-onboarding.md"), text.ToString());
        CliContext.Out(text.ToString());
        CliContext.Out("報告：" + Path.Combine(run, "selftest-onboarding.md"));
        return failed == 0 && rows.Count >= 5 ? 0 : 1;
    }

    private static string Tail(string text, int length = 600) => text.Length > length ? "…" + text[^length..] : text;
}
