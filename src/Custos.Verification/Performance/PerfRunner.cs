using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Foundations;
using Custos.Core.Results;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Statistics.Performance;
using Custos.Verification.Scenarios;

namespace Custos.Verification.Performance;

/// <summary>計測1回の結果。</summary>
public sealed record Measurement(
    int Games,
    int Completed,
    int Moves,
    double ErrorRate,
    IReadOnlyList<double> LatenciesMs,
    double P50Ms,
    double P99Ms,
    double SendLagP99Ms,
    double LoadCpuRatio,
    double ReferenceRatio,
    double AppMemoryBeforeMb,
    double AppMemoryAfterMb,
    double ProbeP99Ms,
    double CpuStealRatio,
    bool Swap,
    MeasurementState State,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> Warnings,
    double WallMs)
{
    /// <summary>JSON にする。</summary>
    public JsonObject ToJson() => new()
    {
        ["games"] = Games,
        ["completed"] = Completed,
        ["moves"] = Moves,
        ["error_rate"] = ErrorRate,
        ["latency_p50_ms"] = P50Ms,
        ["latency_p99_ms"] = P99Ms,
        ["send_lag_p99_ms"] = SendLagP99Ms,
        ["load_cpu_ratio"] = LoadCpuRatio,
        ["reference_ratio"] = ReferenceRatio,
        ["app_memory_before_mb"] = AppMemoryBeforeMb,
        ["app_memory_after_mb"] = AppMemoryAfterMb,
        ["probe_p99_ms"] = ProbeP99Ms,
        ["cpu_steal_ratio"] = CpuStealRatio,
        ["swap"] = Swap,
        ["state"] = State.ToString(),
        ["reasons"] = new JsonArray(Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
        ["warnings"] = new JsonArray(Warnings.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
        ["wall_ms"] = WallMs,
    };
}

/// <summary>
/// 性能の計測（設計書 第13章、第16.5〜16.7節、第23章、第26.4節）。負荷は LLM を使わないボットで出す。
/// 計測ごとに妥当性を確かめ（負荷側の CPU、送信の遅れ、基準ワークロードのずれ、スワップ、CPU の横取り、定常状態）、無効なものは使わない。
/// </summary>
public static class PerfRunner
{
    /// <summary>
    /// 適合テスト F-2〜F-4 の1回の計測の大きさ（perf run の既定と同じ）。以前は4局（2局ずつ同時）で、99パーセンタイルが数十手の最大値とほぼ同じになり、
    /// 同じ条件でも変動係数が 22 % になって F-4 が不合格になっていた（F-3 の「同じビルド同士」も変化 −21 % で、かろうじて差なしだった）。
    /// </summary>
    private const int ConformanceGames = 20;

    private const int ConformanceConcurrency = 5;

    /// <summary>負荷をかけて1回計測する。</summary>
    public static async Task<Measurement> MeasureAsync(IPlatform platform, int games, int concurrency, int seed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var host = platform.Foundation.Performance;
        var runner = new ScenarioRunner(platform, null, _ => { });
        var headers = await runner.BrowserLikeHeadersAsync(cancellationToken).ConfigureAwait(false);
        var protocol = BotProtocolLoader.Load(platform.Workspace);
        var setup = LoadSetup(platform.Workspace);
        var referenceBefore = await host.ReferenceWorkloadMsAsync(cancellationToken).ConfigureAwait(false);
        var memoryBefore = await host.AppMemoryMbAsync(cancellationToken).ConfigureAwait(false);
        var stealBefore = await host.CpuStatAsync(cancellationToken).ConfigureAwait(false);
        var swapBefore = await host.SwapActivityAsync(cancellationToken).ConfigureAwait(false);
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var probeTask = ProbeLoopAsync(platform, probeCts.Token);
        var stopwatch = Stopwatch.StartNew();
        var headerValues = headers.Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value is JsonValue v && v.TryGetValue<string>(out var text) ? text : p.Value?.ToJsonString() ?? string.Empty, StringComparer.Ordinal);
        var load = await platform.Driver.RunLoadAsync(new DriverLoad(games, concurrency, seed, ScenarioRunner.DefaultTransport, headerValues, protocol, setup, TimeSpan.FromMinutes(2)), cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();
        await probeCts.CancelAsync().ConfigureAwait(false);
        var probes = await probeTask.ConfigureAwait(false);
        var memoryAfter = await host.AppMemoryMbAsync(cancellationToken).ConfigureAwait(false);
        var referenceAfter = await host.ReferenceWorkloadMsAsync(cancellationToken).ConfigureAwait(false);
        var stealAfter = await host.CpuStatAsync(cancellationToken).ConfigureAwait(false);
        var swapAfter = await host.SwapActivityAsync(cancellationToken).ConfigureAwait(false);

        // スワップ：計測の間にページの出し入れがあったか（以前は「使用中のスワップが 0 より大きいか」で、
        // 計測と関係なく前に1ページ出ただけのホストでは、すべての計測が無効になっていた）
        var swap = swapAfter > swapBefore;

        var latencies = load.LatencyMs.ToList();
        var lags = load.SendLagMs.ToList();
        var wall = load.WallMs ?? (long)stopwatch.Elapsed.TotalMilliseconds;
        var cpuMs = load.CpuMs;
        var cores = LoadCores(platform);
        var loadCpu = wall <= 0 ? 0 : cpuMs / (wall * cores);
        var errorRate = load.ErrorRate;
        var steal = stealAfter.Total > stealBefore.Total ? (double)(stealAfter.Steal - stealBefore.Steal) / (stealAfter.Total - stealBefore.Total) : 0;
        var slo = SloThreshold(platform);
        var half = latencies.Count / 2;
        var warm = Math.Min(latencies.Count / 10, 20);
        var steady = latencies.Skip(warm).ToList();
        var observation = new MeasurementObservation(
            loadCpu,
            lags.Count > 0 ? Descriptive.Percentile(lags, 0.99) : null,
            slo,
            referenceBefore > 0 ? referenceAfter / referenceBefore : null,
            swap,
            steal,
            steady.Take(steady.Count / 2).ToList(),
            steady.Skip(steady.Count / 2).ToList(),
            errorRate,
            warm > 0);
        var profile = host.Profile != null && platform.Config.Environment.ResourceProfiles.TryGetValue(host.Profile, out var p) ? p : null;
        var verdict = MeasurementValidity.Evaluate(observation, profile?.Validity ?? ValidityCriteria.Default);
        _ = half;
        return new Measurement(
            games,
            load.Completed,
            load.Moves,
            errorRate,
            latencies,
            latencies.Count > 0 ? Descriptive.Percentile(latencies, 0.5) : 0,
            latencies.Count > 0 ? Descriptive.Percentile(latencies, 0.99) : 0,
            lags.Count > 0 ? Descriptive.Percentile(lags, 0.99) : 0,
            Math.Round(loadCpu, 4),
            referenceBefore > 0 ? Math.Round(referenceAfter / referenceBefore, 4) : 1,
            memoryBefore,
            memoryAfter,
            probes.Count > 0 ? Descriptive.Percentile(probes, 0.99) : 0,
            Math.Round(steal, 4),
            swap,
            verdict.State,
            verdict.Reasons,
            verdict.Warnings,
            stopwatch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// 計測を runs 回行う（無効な計測は測り直す。3回続けて無効なら環境の問題として止める。第23.4節）。
    /// </summary>
    public static async Task<(List<Measurement> Valid, List<Measurement> All, bool EnvironmentProblem)> SeriesAsync(IPlatform platform, int runs, int games, int concurrency, int seed, Run? run, string label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var valid = new List<Measurement>();
        var all = new List<Measurement>();
        var consecutiveInvalid = 0;
        await WarmUpAsync(platform, cancellationToken).ConfigureAwait(false);
        while (valid.Count < runs)
        {
            var measurement = await MeasureAsync(platform, games, concurrency, seed + all.Count, cancellationToken).ConfigureAwait(false);
            all.Add(measurement);
            run?.AppendJsonLine($"perf/{label}.jsonl", measurement.ToJson());
            if (measurement.State == MeasurementState.Invalid)
            {
                consecutiveInvalid++;
                if (consecutiveInvalid >= 3)
                {
                    return (valid, all, true);
                }

                continue;
            }

            consecutiveInvalid = 0;
            valid.Add(measurement);
        }

        return (valid, all, false);
    }

    /// <summary>F-1：プロファイルの制限が、アプリのコンテナから見えるか。</summary>
    public static async Task<JsonObject> CheckProfileAsync(IPlatform platform, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var host = platform.Foundation.Performance;
        var profile = platform.Config.Environment.ResourceProfiles[host.Profile ?? string.Empty];
        var readings = await host.ReadProfileAsync(cancellationToken).ConfigureAwait(false);
        var parts = readings.Cgroup.Split('|').Select(s => s.Trim()).ToList();
        var problems = new List<string>();
        if (profile.Nodes.TryGetValue("app", out var app))
        {
            if (app.Cpuset != null && parts.Count > 0 && parts[0] != app.Cpuset)
            {
                problems.Add($"cpuset {parts[0]}（期待 {app.Cpuset}）");
            }

            if (app.MemoryBytes is { } memory && parts.Count > 1 && parts[1] != memory.ToString(CultureInfo.InvariantCulture))
            {
                problems.Add($"memory.max {parts[1]}（期待 {memory}）");
            }
        }

        if (profile.Network != null && !readings.Tc.Contains("netem", StringComparison.Ordinal))
        {
            problems.Add("仮想ネットワークの条件（netem）が適用されていない");
        }

        return new JsonObject
        {
            ["ok"] = problems.Count == 0,
            ["summary"] = problems.Count == 0 ? $"cpuset={parts.ElementAtOrDefault(0)}、memory.max={parts.ElementAtOrDefault(1)}、netem={(readings.Tc.Contains("netem", StringComparison.Ordinal) ? "あり" : "なし")}" : string.Join("、", problems),
            ["cgroup"] = readings.Cgroup.Trim(),
            ["tc"] = readings.Tc.Trim(),
        };
    }

    /// <summary>F-2：負荷を出す側の資源を2倍にしても、結果が変わらないこと。</summary>
    public static async Task<JsonObject> HeadroomAsync(IPlatform platform, Run run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var host = platform.Foundation.Performance;
        var original = await host.LoadCpusetAsync(cancellationToken).ConfigureAwait(false);
        var normal = await SeriesAsync(platform, 3, ConformanceGames, ConformanceConcurrency, 11, run, "headroom-normal", cancellationToken).ConfigureAwait(false);
        var all = await host.HostCpuCountAsync(cancellationToken).ConfigureAwait(false);
        var everything = string.Create(CultureInfo.InvariantCulture, $"0-{all - 1}");
        await host.SetLoadCpusetAsync(everything, cancellationToken).ConfigureAwait(false);
        var doubled = await SeriesAsync(platform, 3, ConformanceGames, ConformanceConcurrency, 11, run, "headroom-doubled", cancellationToken).ConfigureAwait(false);
        await host.SetLoadCpusetAsync(string.IsNullOrEmpty(original) ? everything : original, cancellationToken).ConfigureAwait(false);
        var a = normal.Valid.Select(m => m.P99Ms).ToList();
        var b = doubled.Valid.Select(m => m.P99Ms).ToList();
        var comparison = Comparison.Compare(a, b, 0.20, 3, 0.5);
        var maxLoad = normal.All.Select(m => m.LoadCpuRatio).DefaultIfEmpty(0).Max();
        var ok = comparison.Outcome == ComparisonOutcome.NoDifference && maxLoad < 0.70;
        return new JsonObject
        {
            ["ok"] = ok,
            ["summary"] = $"負荷側の CPU 使用率の最大 {maxLoad:P0}。資源を2倍にしたときの99パーセンタイルの比較：{comparison.Outcome}（変化 {comparison.RelativeChange:P1}）",
            ["normal"] = new JsonArray(normal.All.Select(m => (JsonNode?)m.ToJson()).ToArray()),
            ["doubled"] = new JsonArray(doubled.All.Select(m => (JsonNode?)m.ToJson()).ToArray()),
        };
    }

    /// <summary>F-3：同じビルド同士で「差なし」、性能のカナリア（プロキシで遅延を注入）で「劣化あり」（第23.3節）。</summary>
    public static async Task<JsonObject> NegativePositiveAsync(IPlatform platform, Run run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var runs = 5;
        var baseline = await SeriesAsync(platform, runs, ConformanceGames, ConformanceConcurrency, 21, run, "negative-a", cancellationToken).ConfigureAwait(false);
        var same = await SeriesAsync(platform, runs, ConformanceGames, ConformanceConcurrency, 21, run, "negative-b", cancellationToken).ConfigureAwait(false);

        // 性能のカナリア：アプリから利用者へのすべてのイベントを 120 ms 遅らせる（基盤の異常の規則。イベントの見分け方はドライバが基盤のプロキシの形に直す）
        var canaryRules = platform.Driver.CompileFaultRules([new JsonObject { ["name"] = "perf-canary-delay", ["action"] = "delay", ["ms"] = 120, ["match"] = new JsonObject { ["event"] = "*", ["dir"] = "s2c" } }]);
        await platform.Foundation.SetFaultRulesAsync(canaryRules, cancellationToken).ConfigureAwait(false);
        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        var canary = await SeriesAsync(platform, runs, ConformanceGames, ConformanceConcurrency, 21, run, "positive-canary", cancellationToken).ConfigureAwait(false);
        await platform.Foundation.SetFaultRulesAsync([], cancellationToken).ConfigureAwait(false);
        var detect = Detectable(platform);
        var maxCv = Comparison.MaxCoefficientOfVariation(detect, runs);
        var negative = Comparison.Compare(baseline.Valid.Select(m => m.P99Ms).ToList(), same.Valid.Select(m => m.P99Ms).ToList(), detect, runs, Math.Max(maxCv, 0.5));
        var positive = Comparison.Compare(baseline.Valid.Select(m => m.P99Ms).ToList(), canary.Valid.Select(m => m.P99Ms).ToList(), detect, runs, Math.Max(maxCv, 0.5));
        var ok = negative.Outcome == ComparisonOutcome.NoDifference && positive.Outcome == ComparisonOutcome.Regression;
        return new JsonObject
        {
            ["ok"] = ok,
            ["summary"] = $"同じビルド同士：{negative.Outcome}（変化 {negative.RelativeChange:P1}）、性能のカナリア：{positive.Outcome}（変化 {positive.RelativeChange:P1}）",
            ["negative"] = Describe(negative),
            ["positive"] = Describe(positive),
        };
    }

    /// <summary>F-4：同じ条件で複数回計測し、ばらつき（変動係数）が許容範囲内であること。</summary>
    public static async Task<JsonObject> VarianceAsync(IPlatform platform, Run run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var profile = platform.Config.Environment.ResourceProfiles[platform.Foundation.Performance.Profile ?? string.Empty];
        var series = await SeriesAsync(platform, profile.Validity.Runs, ConformanceGames, ConformanceConcurrency, 31, run, "variance", cancellationToken).ConfigureAwait(false);

        // ばらつきを見るパーセンタイルはプロファイルの validity.variance_percentile（既定 99）
        var percentile = profile.Validity.VariancePercentile;
        var values = VarianceValues(series.Valid, percentile);
        var verdict = MeasurementValidity.EvaluateSeries(values, profile.Validity);
        var label = (percentile * 100).ToString("0.#", CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["ok"] = verdict.Comparable && !series.EnvironmentProblem,
            ["summary"] = $"{values.Count} 回の{label}パーセンタイルの変動係数 {verdict.CoefficientOfVariation:P1}（上限 {profile.Validity.MaxCv:P1}）{(series.EnvironmentProblem ? "。3回続けて無効になった（環境の問題）" : string.Empty)}",
            ["percentile"] = percentile,
            ["values_ms"] = new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(Math.Round(v, 1))).ToArray()),
            ["reasons"] = new JsonArray(verdict.Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
        };
    }

    /// <summary>F-4 で比べる値：各計測の応答時間の、指定したパーセンタイル（0〜1）。応答のない計測は除く。</summary>
    public static IReadOnlyList<double> VarianceValues(IEnumerable<Measurement> measurements, double percentile)
    {
        ArgumentNullException.ThrowIfNull(measurements);
        return measurements.Where(m => m.LatenciesMs.Count > 0).Select(m => Descriptive.Percentile(m.LatenciesMs, percentile)).ToList();
    }

    /// <summary>容量：基準を守れる最大の同時対局数（第23.6節の「換算するのは容量」、第26.4節）。</summary>
    public static async Task<JsonObject> CapacityAsync(IPlatform platform, Run run, int maxConcurrency, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var slo = SloThreshold(platform) ?? 300;
        var steps = new JsonArray();
        await WarmUpAsync(platform, cancellationToken).ConfigureAwait(false);
        var capacity = 0;
        var bottleneck = "unknown";
        for (var concurrency = 1; concurrency <= maxConcurrency; concurrency *= 2)
        {
            // 無効な計測（負荷側の遅れ、基準ワークロードのずれなど）は「基準を守れない」ではなく「分からない」なので、
            // 測り直す（3回続けて無効なら環境の問題として止める。第23.4節。以前は1回目の無効で容量 0 になっていた）
            Measurement? measurement = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                // 対局数は、同時数の2倍と、perf run の既定（10 対局）の大きい方。同時1〜4のときに2〜8対局（数十手）しかないと、
                // 99パーセンタイルが最大値とほぼ同じになり、1回の再送（損失 0.5 % のプロファイル）で基準を超えて容量が決まってしまう
                measurement = await MeasureAsync(platform, Math.Max(10, concurrency * 2), concurrency, 41 + concurrency + (attempt * 1000), cancellationToken).ConfigureAwait(false);
                run.AppendJsonLine("perf/capacity.jsonl", measurement.ToJson());
                if (measurement.State != MeasurementState.Invalid)
                {
                    break;
                }
            }

            if (measurement == null || measurement.State == MeasurementState.Invalid)
            {
                steps.Add(new JsonObject { ["concurrency"] = concurrency, ["state"] = "Invalid", ["reasons"] = new JsonArray((measurement?.Reasons ?? []).Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()) });
                bottleneck = "environment";
                break;
            }

            var within = measurement.P99Ms <= slo && measurement.ErrorRate <= 0.001;
            steps.Add(new JsonObject { ["concurrency"] = concurrency, ["p99_ms"] = measurement.P99Ms, ["error_rate"] = measurement.ErrorRate, ["state"] = measurement.State.ToString(), ["within_slo"] = within });
            if (!within)
            {
                bottleneck = measurement.LoadCpuRatio > 0.7 ? "load_generator" : measurement.ProbeP99Ms > 50 ? "app_cpu" : "latency";
                break;
            }

            capacity = concurrency;
        }

        return new JsonObject { ["capacity_concurrent_games"] = capacity, ["slo_ms"] = slo, ["bottleneck"] = bottleneck, ["steps"] = steps };
    }

    private static JsonObject Describe(ComparisonResult result) => new()
    {
        ["outcome"] = result.Outcome.ToString(),
        ["relative_change"] = double.IsNaN(result.RelativeChange) ? null : result.RelativeChange,
        ["p_worse"] = double.IsNaN(result.PValueWorse) ? null : result.PValueWorse,
        ["reasons"] = new JsonArray(result.Reasons.Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
    };

    private static double Detectable(IPlatform platform) =>
        platform.Foundation.Performance.Profile is { } name && platform.Config.Environment.ResourceProfiles.TryGetValue(name, out var p) ? p.Validity.DetectRegression : 0.2;

    private static double? SloThreshold(IPlatform platform) =>
        platform.Config.Performance?.Slo.FirstOrDefault(s => s.Profile == platform.Foundation.Performance.Profile && s.Unit == "ms")?.Threshold;

    private static int LoadCores(IPlatform platform)
    {
        if (platform.Foundation.Performance.Profile is { } name && platform.Config.Environment.ResourceProfiles.TryGetValue(name, out var p) && p.Nodes.TryGetValue("load", out var load))
        {
            if (load.Cpus is { } cpus)
            {
                return Math.Max(1, (int)cpus);
            }
        }

        return 1;
    }

    /// <summary>検証用リポジトリの scenarios/perf/setup.yaml（1対局の準備：登録、部屋、参加、準備完了）。</summary>
    private static JsonArray LoadSetup(Workspace workspace)
    {
        var path = Path.Combine(workspace.VerifyRepo, "scenarios", "perf", "setup.yaml");
        if (!File.Exists(path))
        {
            throw new CustosException($"負荷のボットの準備の手順がありません：{path}");
        }

        var scenario = Scenario.Load(path);
        return new JsonArray(scenario.Steps.Where(s => s.Kind == "emit").Select(s => (JsonNode?)s.Args.DeepClone()).ToArray());
    }

    /// <summary>
    /// 計測の前に基準ワークロード（決まった小さな計算。第23.1節）を一度回して捨てる。起動直後の1回目は遅く（実測で約3倍）、最初の計測が
    /// 「基準ワークロードがずれた」で毎回無効になっていた。
    /// </summary>
    private static Task<double> WarmUpAsync(IPlatform platform, CancellationToken cancellationToken) => platform.Foundation.Performance.ReferenceWorkloadMsAsync(cancellationToken);

    /// <summary>
    /// 計測の間、アプリの応答時間を外から測る（イベントループの遅れの近似。第25.2節）。ドライバの健康の確認（管理側からアプリのポートへの握手）にかかった時間。
    /// </summary>
    private static async Task<List<double>> ProbeLoopAsync(IPlatform platform, CancellationToken cancellationToken)
    {
        var values = new List<double>();
        var driver = platform.Driver;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var watch = Stopwatch.StartNew();
                await driver.HealthAsync(CancellationToken.None).ConfigureAwait(false);
                values.Add(watch.Elapsed.TotalMilliseconds);
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }

        return values;
    }
}
