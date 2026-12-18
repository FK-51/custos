using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Cli.Kit;
using Custos.Core.Util;
using Custos.Verification.Kit;

namespace Custos.Cli.Commands;

/// <summary>custos adapter：適合キット（作業指示書 第4.4節、タスク7〜10、付録C）。</summary>
public static class AdapterKitCommands
{
    /// <summary>custos adapter verify：適合キットで、ドライバを判定する。</summary>
    public static async Task<int> VerifyAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var driver = args.Get("driver") ?? throw new CustosException("--driver を指定してください（例：web-socketio）");
        var set = args.Get("set") ?? "visible";
        if (set is not ("visible" or "hidden" or "all"))
        {
            throw new CustosException("--set は visible、hidden、all のどれかにしてください");
        }

        var quick = args.Flag("quick");
        var trials = (int)args.Number("trials", quick ? 3 : 100);
        IReadOnlySet<string>? only = null;
        if (args.Get("only") is { } list)
        {
            only = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            var unknown = only.Except(KitOptions.CheckNames, StringComparer.Ordinal).ToList();
            if (unknown.Count > 0)
            {
                throw new CustosException($"知らない検査です：{string.Join(", ", unknown)}（使えるもの：{string.Join(", ", KitOptions.CheckNames)}）");
            }
        }

        var framework = KitPlaces.FrameworkRepo(args);
        var kitData = KitPlaces.DataDir(args);
        var subjects = KitPlaces.Subjects(framework, KitPlaces.HiddenRoot(args), driver, set, args.Get("subject"));
        if (subjects.Count == 0)
        {
            throw new CustosException($"ドライバ {driver} の題材がありません（--set {set}）");
        }

        var started = DateTimeOffset.UtcNow;

        // 版は、回す前に取る（回したのはこの版のコード）。回している間に変わったら、取り込みに使えない記録にする
        var (commit, dirty) = await KitPlaces.FrameworkCommitAsync(framework, cancellationToken).ConfigureAwait(false);
        var kitVersion = KitPlaces.KitVersion(framework);
        var driverVersion = KitPlaces.DriverVersion(framework, driver);
        var subjectVersions = subjects.Select(s => s.Version).ToList();
        var environment = new CliKitEnvironment(framework, kitData, args.Get("docker-host"), CliContext.Log);
        var runner = new KitRunner(environment, new KitOptions(set, trials, only), framework, CliContext.Log);
        var results = await runner.RunAsync(subjects, cancellationToken).ConfigureAwait(false);
        var changedDuringRun = KitPlaces.KitVersion(framework) != kitVersion || KitPlaces.DriverVersion(framework, driver) != driverVersion
            || !subjects.Select(s => s.Version).SequenceEqual(subjectVersions, StringComparer.Ordinal);
        var passed = results.Count > 0 && results.All(r => r.Outcome != KitCheckResult.Failed);
        var complete = only == null && !quick && trials >= 100 && !changedDuringRun;
        var record = new JsonObject
        {
            ["kind"] = "adapter-verify",
            ["driver"] = driver,
            ["set"] = set,
            ["trials"] = trials,
            ["quick"] = quick,
            ["only"] = only == null ? null : new JsonArray(only.Order(StringComparer.Ordinal).Select(o => (JsonNode?)JsonValue.Create(o)).ToArray()),
            ["complete"] = complete,
            ["changed_during_run"] = changedDuringRun,
            ["passed"] = passed,
            ["started_at"] = started.ToString("O", CultureInfo.InvariantCulture),
            ["finished_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["versions"] = new JsonObject
            {
                ["framework_commit"] = commit,
                ["framework_dirty"] = dirty,
                ["kit"] = kitVersion,
                ["driver"] = driverVersion,
                ["driver_declaration"] = runner.Declaration == null ? null : new JsonObject
                {
                    ["name"] = runner.Declaration.Name,
                    ["version"] = runner.Declaration.Version,
                    ["protocol_version"] = runner.Declaration.ProtocolVersion,
                    ["capabilities"] = new JsonArray(runner.Declaration.Capabilities.Select(c => (JsonNode?)JsonValue.Create($"{c.Name}@{c.Version.ToString(CultureInfo.InvariantCulture)}")).ToArray()),
                },
                ["in_app_part_override"] = Environment.GetEnvironmentVariable("CUSTOS_KIT_IN_APP_PART"),
                ["subjects"] = new JsonArray(subjects.Select((s, i) => (JsonNode?)new JsonObject
                {
                    ["name"] = s.Hidden ? "hidden" : s.Name,
                    ["version"] = subjectVersions[i],
                }).ToArray()),
            },
            ["results"] = new JsonArray(results.Select(r => (JsonNode?)r.ToJson()).ToArray()),
        };
        var path = KitPlaces.SaveRecord(kitData, "verify", record);
        if (context.JsonOutput)
        {
            CliContext.OutJson(record);
        }
        else
        {
            CliContext.Out($"# 適合キット：ドライバ {driver}（--set {set}、試行 {trials} 回{(quick ? "、速い型" : string.Empty)}）");
            CliContext.Out(string.Empty);
            CliContext.Out("| 検査 | 題材 | 版 | 結果 | 根拠 |");
            CliContext.Out("|---|---|---|---|---|");
            foreach (var r in results)
            {
                CliContext.Out($"| {r.Check} | {r.Subject} | {r.Variant} | {r.Outcome} | {r.Summary.Replace("|", "\\|", StringComparison.Ordinal)} |");
            }

            foreach (var r in results.Where(r => r.Outcome == KitCheckResult.Failed))
            {
                CliContext.Out(string.Empty);
                CliContext.Out($"## {r.Check}（{r.Subject}、{r.Variant}）の問題");
                foreach (var problem in r.Problems.Take(20))
                {
                    CliContext.Out("- " + problem);
                }
            }

            CliContext.Out(string.Empty);
            CliContext.Out($"{(passed ? "合格" : "不合格")}（{results.Count(r => r.Outcome == KitCheckResult.Passed)} 合格、{results.Count(r => r.Outcome == KitCheckResult.Failed)} 不合格、{results.Count(r => r.Outcome == KitCheckResult.Skipped)} 対象外）。"
                + (complete ? string.Empty : "取り込みの条件には、--set all、試行 100 回以上、全検査の実行が要る。"));
            CliContext.Out($"記録：{path}（result_hash {record["result_hash"]}）");
        }

        return passed ? 0 : 1;
    }

    /// <summary>
    /// custos adapter mutants：変異ごとにキットを回し、キットが不合格にしたか（変異を落としたか）を一覧にする（タスク8）。
    /// 変異ごとに回すのは、その変異の「落とすべき検査」（checks）だけ。先に、変異なしで同じ検査が合格することを確かめる。
    /// </summary>
    public static async Task<int> MutantsAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var driver = args.Get("driver") ?? throw new CustosException("--driver を指定してください（例：web-socketio）");
        var set = args.Get("set") ?? "visible";
        if (set is not ("visible" or "hidden" or "all"))
        {
            throw new CustosException("--set は visible、hidden、all のどれかにしてください（変異の一覧）");
        }

        var quick = args.Flag("quick");
        var trials = (int)args.Number("trials", quick ? 3 : 100);
        var framework = KitPlaces.FrameworkRepo(args);
        var kitData = KitPlaces.DataDir(args);
        var hiddenRoot = KitPlaces.HiddenRoot(args);
        var mutants = new List<KitMutant>();
        if (set is "visible" or "all")
        {
            mutants.AddRange(KitMutants.Load(Path.Combine(framework, "kit", "mutants", "visible", driver + ".yaml"), hidden: false));
        }

        if (set is "hidden" or "all")
        {
            if (hiddenRoot == null || !Directory.Exists(hiddenRoot))
            {
                throw new CustosException($"隠しの変異の置き場所がありません（環境変数 {KitPlaces.HiddenVariable} か --hidden-dir）");
            }

            mutants.AddRange(KitMutants.Load(Path.Combine(hiddenRoot, "mutants", driver + ".yaml"), hidden: true));
        }

        if (args.Get("only") is { } only)
        {
            var wanted = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
            mutants = mutants.Where(m => wanted.Contains(m.Id)).ToList();
        }

        if (mutants.Count == 0)
        {
            throw new CustosException($"ドライバ {driver} の変異がありません（--set {set}）");
        }

        // 題材は見える題材（--subjects all で隠しの題材も）
        var subjects = KitPlaces.Subjects(framework, hiddenRoot, driver, args.Get("subjects") ?? "visible", args.Get("subject"));
        if (subjects.Count == 0)
        {
            throw new CustosException($"ドライバ {driver} の題材がありません");
        }

        var started = DateTimeOffset.UtcNow;
        var baseEnvironment = new CliKitEnvironment(framework, kitData, args.Get("docker-host"), CliContext.Log);
        var rows = new JsonArray();
        var baselinePassed = true;
        if (!args.Flag("no-baseline"))
        {
            var checks = mutants.SelectMany(m => m.Checks).ToHashSet(StringComparer.Ordinal);
            CliContext.Log($"== 変異なしで、検査（{string.Join("、", checks.Order(StringComparer.Ordinal))}）が合格することを確かめます");
            var baseline = await new KitRunner(baseEnvironment, new KitOptions("visible", trials, checks), framework, CliContext.Log).RunAsync(subjects, cancellationToken).ConfigureAwait(false);
            baselinePassed = baseline.All(r => r.Outcome != KitCheckResult.Failed);
            rows.Add(new JsonObject
            {
                ["mutant"] = "baseline",
                ["checks"] = new JsonArray(checks.Order(StringComparer.Ordinal).Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                ["passed"] = baselinePassed,
                ["results"] = new JsonArray(baseline.Select(r => (JsonNode?)r.ToJson()).ToArray()),
            });
        }

        var hiddenIndex = 0;
        foreach (var mutant in mutants)
        {
            var label = mutant.Hidden ? "hidden-" + (++hiddenIndex).ToString(CultureInfo.InvariantCulture) : mutant.Id;
            CliContext.Log($"== 変異 {label}{(mutant.Hidden ? string.Empty : "：" + mutant.Description)}");
            var previousPart = Environment.GetEnvironmentVariable(KitMutants.InAppPartVariable);
            var previousProduction = Environment.GetEnvironmentVariable(KitMutants.InAppPartInProductionVariable);
            try
            {
                if (mutant.InAppPartPatch != null)
                {
                    Environment.SetEnvironmentVariable(KitMutants.InAppPartVariable, await PrepareInAppPartAsync(framework, kitData, driver, label, mutant.InAppPartPatch, cancellationToken).ConfigureAwait(false));
                }

                if (mutant.InAppPartInProduction)
                {
                    Environment.SetEnvironmentVariable(KitMutants.InAppPartInProductionVariable, "1");
                }

                var environment = new MutantKitEnvironment(baseEnvironment, mutant);
                var results = await new KitRunner(environment, new KitOptions("visible", trials, mutant.Checks.ToHashSet(StringComparer.Ordinal)), framework, CliContext.Log).RunAsync(subjects, cancellationToken).ConfigureAwait(false);
                var killed = results.Any(r => r.Outcome == KitCheckResult.Failed);
                rows.Add(new JsonObject
                {
                    ["mutant"] = label,
                    ["description"] = mutant.Hidden ? null : mutant.Description,
                    ["kind"] = mutant.Hidden ? null : mutant.Kind,
                    ["checks"] = new JsonArray(mutant.Checks.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                    ["killed"] = killed,
                    ["failed_checks"] = new JsonArray(results.Where(r => r.Outcome == KitCheckResult.Failed).Select(r => (JsonNode?)JsonValue.Create($"{r.Check}（{r.Subject}、{r.Variant}）")).ToArray()),
                    ["results"] = mutant.Hidden ? null : new JsonArray(results.Select(r => (JsonNode?)r.ToJson()).ToArray()),
                });
                CliContext.Log($"   変異 {label}：{(killed ? "落とした" : "落とせなかった")}");
            }
            finally
            {
                Environment.SetEnvironmentVariable(KitMutants.InAppPartVariable, previousPart);
                Environment.SetEnvironmentVariable(KitMutants.InAppPartInProductionVariable, previousProduction);
            }
        }

        var mutantRows = rows.OfType<JsonObject>().Where(r => r["mutant"]?.ToString() != "baseline").ToList();
        var allKilled = mutantRows.All(r => r["killed"]?.GetValue<bool>() == true);
        var (commit, dirty) = await KitPlaces.FrameworkCommitAsync(framework, cancellationToken).ConfigureAwait(false);
        var record = new JsonObject
        {
            ["kind"] = "adapter-mutants",
            ["driver"] = driver,
            ["set"] = set,
            ["trials"] = trials,
            ["quick"] = quick,
            ["baseline_passed"] = baselinePassed,
            ["all_killed"] = allKilled,
            ["killed"] = mutantRows.Count(r => r["killed"]?.GetValue<bool>() == true),
            ["total"] = mutantRows.Count,
            ["started_at"] = started.ToString("O", CultureInfo.InvariantCulture),
            ["finished_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["versions"] = new JsonObject
            {
                ["framework_commit"] = commit,
                ["framework_dirty"] = dirty,
                ["kit"] = KitPlaces.KitVersion(framework),
                ["driver"] = KitPlaces.DriverVersion(framework, driver),
                ["subjects"] = new JsonArray(subjects.Select(s => (JsonNode?)new JsonObject { ["name"] = s.Hidden ? "hidden" : s.Name, ["version"] = s.Version }).ToArray()),
            },
            ["mutants"] = rows,
        };
        var path = KitPlaces.SaveRecord(kitData, "mutants", record);
        if (context.JsonOutput)
        {
            CliContext.OutJson(record);
        }
        else
        {
            CliContext.Out($"# 適合キットの検出力：ドライバ {driver} の変異（--set {set}、試行 {trials} 回{(quick ? "、速い型" : string.Empty)}）");
            CliContext.Out(string.Empty);
            CliContext.Out($"変異なしの検査：{(baselinePassed ? "合格" : "不合格（変異の結果は当てにならない）")}");
            CliContext.Out(string.Empty);
            CliContext.Out("| 変異 | 内容 | 回した検査 | 結果 | 不合格になった検査 |");
            CliContext.Out("|---|---|---|---|---|");
            foreach (var row in mutantRows)
            {
                var failed = string.Join("、", (row["failed_checks"] as JsonArray ?? []).Select(f => f?.ToString()));
                CliContext.Out($"| {row["mutant"]} | {row["description"] ?? "（隠し）"} | {string.Join("、", (row["checks"] as JsonArray ?? []).Select(c => c?.ToString()))} | {(row["killed"]?.GetValue<bool>() == true ? "落とした" : "**落とせなかった**")} | {failed} |");
            }

            CliContext.Out(string.Empty);
            CliContext.Out($"{record["killed"]}/{record["total"]} の変異を落とした。記録：{path}");
        }

        return allKilled && baselinePassed ? 0 : 1;
    }

    /// <summary>
    /// custos adapter coverage：アダプタの常時の自己検査（タスク10）。いまの（または --session の）セッションで、ドライバが基盤の生の記録のどれだけを事実にできたか、
    /// 読めなかったもの、読めなかった状態のキー、完了待ちの直後の出来事を表示する。結果は実行（adapter-coverage）として残し、しきい値を下回れば印を付ける。
    /// </summary>
    public static Task<int> CoverageAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var platform = context.Adapter.Platform;
        var session = args.Get("session");
        var driver = session == null ? platform.Driver : platform.DriverFor(session);
        var thresholds = new CoverageThresholds(
            args.Get("threshold-records") is { } r ? double.Parse(r, NumberStyles.Float, CultureInfo.InvariantCulture) : CoverageThresholds.Default.Records,
            args.Get("threshold-bytes") is { } b ? double.Parse(b, NumberStyles.Float, CultureInfo.InvariantCulture) : CoverageThresholds.Default.Bytes);
        if (session != null && session != platform.Foundation.SessionId)
        {
            throw new CustosException("--session は、いまのセッションだけに対応しています（生の記録の目録は、いまのセッションのものを読む）");
        }

        var coverage = AdapterCoverage.Measure(platform.Foundation, driver, context.Config, thresholds);
        coverage["session"] = platform.Foundation.SessionId;
        var below = (coverage["below_threshold"] as JsonArray ?? []).Count > 0;
        var run = context.Results.Begin("adapter-coverage", context.Config.Hash, context.Config.FileHashes, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["adapter_scope"] = below ? "below_threshold" : "ok",
            ["session"] = platform.Foundation.SessionId,
        });
        run.WriteJson("adapter-coverage.json", coverage);
        run.Seal(below ? "failed" : "completed");
        if (context.JsonOutput)
        {
            CliContext.OutJson(coverage);
        }
        else
        {
            CliContext.Out($"# アダプタの範囲（セッション {platform.Foundation.SessionId}）");
            CliContext.Out($"事実にできた記録：{coverage["records_covered"]}/{coverage["records"]}（{coverage["records_ratio"]?.GetValue<double>():P1}）、バイト数：{coverage["bytes_covered"]}/{coverage["bytes"]}（{coverage["bytes_ratio"]?.GetValue<double>():P1}）");
            CliContext.Out($"アプリから届いたもののバイト数：{coverage["from_app_bytes_covered"]}/{coverage["from_app_bytes"]}（{coverage["from_app_bytes_ratio"]?.GetValue<double>():P1}。しきい値はこちらで見る）");
            foreach (var kind in (coverage["uncovered_kinds"] as JsonArray ?? []).OfType<JsonObject>())
            {
                CliContext.Out($"  事実にならなかった記録：{kind["kind"]} {kind["records"]} 件（{kind["bytes"]} バイト）");
            }

            CliContext.Out($"完了待ち {coverage["settles"]} 回のうち、返った直後に出来事が出た回数：{coverage["events_after_settle"]}");
            var findings = coverage["adapter_scope_findings"] as JsonArray ?? [];
            CliContext.Out(findings.Count == 0 ? "アダプタの範囲の指摘：なし" : "アダプタの範囲の指摘（アプリの不具合とは別）：");
            foreach (var finding in findings)
            {
                CliContext.Out("- " + finding);
            }

            CliContext.Out($"実行 {run.Id} に残しました{(below ? "（しきい値を下回ったので、成熟度の表示に出します）" : string.Empty)}");
        }

        return Task.FromResult(below ? 1 : 0);
    }

    /// <summary>変異 M17 などの、アプリの中の部品の複製に差分を当てる。返り値は複製の置き場所。</summary>
    private static async Task<string> PrepareInAppPartAsync(string framework, string kitData, string driver, string label, string patch, CancellationToken cancellationToken)
    {
        var source = Path.Combine(framework, "drivers", driver, "testapi");
        var target = Path.Combine(kitData, "mutants", driver, label, "testapi");
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Contains("node_modules", StringComparer.Ordinal))
            {
                continue;
            }

            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? target);
            File.Copy(file, destination, overwrite: true);
        }

        var applied = await ProcessRunner.RunAsync("patch", ["-p1", "-s", "-i", patch], null, target, null, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        applied.EnsureSuccess($"変異 {label} の差分を、アプリの中の部品の複製に当てる");
        return target;
    }
}
