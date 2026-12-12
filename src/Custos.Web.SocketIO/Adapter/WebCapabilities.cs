using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Agents;
using Custos.Core.Calibration;
using Custos.Core.Config;
using Custos.Core.Judging;
using Custos.Core.Results;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Statistics.Performance;
using Custos.Web.SocketIO.Agents;
using Custos.Web.SocketIO.Calibration;
using Custos.Web.SocketIO.Determinism;
using Custos.Verification.Judges;
using Custos.Web.SocketIO.Performance;
using Custos.Verification.Probes;
using Custos.Web.SocketIO.Repro;
using Custos.Verification.Scenarios;

namespace Custos.Web.SocketIO.Adapter;

/// <summary>段階1の機械判定（汎用の判定器、ボット、ファジング、局面・権威・隠し情報の検査、参照モデル、静的解析）。</summary>
internal sealed class WebJudging : IMachineJudging
{
    private readonly WebSocketIOAdapter _adapter;

    public WebJudging(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public async Task<JudgingResult> JudgeAsync(Run run, long since, Scenario? scenario, CancellationToken cancellationToken)
    {
        var lab = _adapter.Lab;
        var baseline = await JudgeContext.CaptureAsync(lab.Platform(), cancellationToken).ConfigureAwait(false) with { RecordsSeq = since };
        if (scenario != null)
        {
            baseline = await JudgeContext.CaptureAsync(lab.Platform(), cancellationToken).ConfigureAwait(false);
            var result = await new ScenarioRunner(lab.Platform(), run, _adapter.Log).RunAsync(scenario, cancellationToken).ConfigureAwait(false);
            run.WriteJson("scenario.json", JsonNode.Parse(Json.SerializeCompact(result)));
            await lab.SettleAsync(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        }

        var reports = await JudgeRunner.RunAsync(new JudgeContext(lab.Platform(), run, baseline), JudgeRunner.Stage1(), cancellationToken).ConfigureAwait(false);
        return new JudgingResult(reports.SelectMany(r => r.Findings).ToList(), JudgeRunner.Summarize(reports));
    }

    public async Task<JudgingResult> BotPlayAsync(Run run, int games, int seed, bool reset, CancellationToken cancellationToken)
    {
        var (played, findings, reports) = await new BotPlayRunner(_adapter, run, _adapter.Log).RunAsync(games, seed, reset, cancellationToken).ConfigureAwait(false);
        var summary = new StringBuilder();
        summary.AppendLine(CultureInfo.InvariantCulture, $"対局 {played.Count} 回：最後まで {played.Count(g => g.StopReason == "all_finished")} 回、平均 {(played.Count == 0 ? 0 : played.Average(g => g.Moves)):F1} 手、平均 {(played.Count == 0 ? 0 : played.Average(g => g.Seconds)):F1} 秒");
        summary.Append(JudgeRunner.Summarize(reports));
        return new JudgingResult(findings, summary.ToString());
    }

    public Task<IReadOnlyList<Finding>> FuzzAsync(Run run, IReadOnlyList<string> events, int rounds, int seed, CancellationToken cancellationToken) =>
        new EventFuzzer(_adapter, run, seed, _adapter.Log).RunAsync(events, rounds, cancellationToken);

    public Task<IReadOnlyList<Finding>> PhasesAsync(Run run, CancellationToken cancellationToken) =>
        new PhaseProber(_adapter, run, _adapter.Log).RunAsync(cancellationToken);

    public Task<IReadOnlyList<Finding>> AuthorityAsync(Run run, CancellationToken cancellationToken) =>
        new AuthorityProber(_adapter, run, _adapter.Log).RunAsync(cancellationToken);

    public Task<IReadOnlyList<Finding>> SecretsAsync(Run run, CancellationToken cancellationToken) =>
        new SecurityProber(_adapter, run, _adapter.Log).RunAsync(cancellationToken);

    public Task<(JsonObject Summary, IReadOnlyList<Finding> Findings)> ReferenceAsync(Run run, string? game, CancellationToken cancellationToken) =>
        new ReferenceHarness(_adapter.Lab, run, _adapter.Log).RunAsync(game, cancellationToken);

    public IReadOnlyList<Finding> StaticChecks(Run run) => Custos.Verification.Probes.StaticChecks.Run(_adapter.Workspace, run);
}

/// <summary>段階2の再現性（再生、決定性、制限時間、切断と再起動）。</summary>
internal sealed class WebReproduction : IReproduction
{
    private readonly WebSocketIOAdapter _adapter;

    public WebReproduction(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public Task<IReadOnlyList<Finding>> ReplayAsync(Run run, string? game, CancellationToken cancellationToken) =>
        new ReplayChecker(_adapter.Lab, run, _adapter.Log).RunAsync(game, cancellationToken);

    public async Task<JudgingResult> DeterminismAsync(Run run, int runs, string? scenario, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var result = await new DeterminismRunner(_adapter.Lab, run).MeasureAsync(runs, cancellationToken, scenario).ConfigureAwait(false);
        run.WriteJson("determinism.json", result.ToJson());
        var findings = new List<Finding>();
        if (result.Grade == "statistical")
        {
            findings.Add(Finding.Create("determinism", "not_reproducible", Severity.Medium, 2, "reproducibility", $"同じスナップショット・同じ入力で {runs} 回実行すると、正規化しても状態が一致しません（等級：{result.GradeLabel}。食い違うキー：{string.Join(", ", result.DifferingKeys.Take(8))}）", null, [new Core.Conformance.Evidence("測定", "determinism.json")], "determinism"));
        }

        var summary = string.Create(CultureInfo.InvariantCulture, $"決定性の等級：{result.GradeLabel}（{runs} 回。除外したキー {result.VolatileCount} 個。食い違うキー {result.DifferingKeys.Count} 個）");
        return new JudgingResult(findings, summary);
    }

    public Task<IReadOnlyList<Finding>> TimeAsync(Run run, CancellationToken cancellationToken) =>
        new TimeProber(_adapter.Lab, run, _adapter.Log).RunAsync(cancellationToken);

    public Task<IReadOnlyList<Finding>> DisruptionAsync(Run run, CancellationToken cancellationToken) =>
        new DisruptionProber(_adapter.Lab, run, _adapter.Log).RunAsync(cancellationToken);
}

/// <summary>段階3の AI の役（Claude Code をサンドボックスで動かす。scripted は AI を使わない代役）。</summary>
internal sealed class WebAgentRoles : IAgentRoles
{
    private readonly WebSocketIOAdapter _adapter;

    public WebAgentRoles(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public string? AgentUnavailable(string agent) => AgentLaunchers.Create(_adapter.Lab, agent).Unavailable();

    public IExplorer CreateExplorer(Run run, RoleAgent explorer)
    {
        ArgumentNullException.ThrowIfNull(explorer);
        return explorer.IsScripted ? new ScriptedExplorer(_adapter.Lab, run, _adapter.Log) : new AgentExplorer(_adapter.Lab, run, explorer);
    }

    public IReportChecker CreateReportChecker(LedgerDefinition definition, IReadOnlyList<LedgerEntry> ledger) =>
        new ReportChecker(_adapter.Lab, definition, ledger);

    public Task<IReadOnlyList<LoopIteration>> LoopAsync(
        Run run,
        int iterations,
        int targets,
        RoleAgent explorer,
        RoleAgent fixer,
        Func<string, string, CancellationToken, Task<string?>> commit,
        Func<IEnumerable<Finding>, string, IReadOnlyList<(string Fingerprint, string BugId, bool Created)>> registerFindings,
        CancellationToken cancellationToken) =>
        new LoopRunner(_adapter.Lab, run, _adapter.Log).RunAsync(iterations, targets, explorer, fixer, commit, registerFindings, cancellationToken);

    public Task<(bool Changed, string Detail)> ProposeFixAsync(Run run, RoleAgent fixer, string bugId, string reproduction, CancellationToken cancellationToken) =>
        new Fixer(_adapter.Lab, run, fixer, _adapter.Log).ProposeAsync(bugId, reproduction, cancellationToken);

    public Task ResetFixWorkspaceAsync(CancellationToken cancellationToken) => Fixer.ResetWorkspaceAsync(_adapter.Lab, cancellationToken);

    public Task<(JsonObject Summary, IReadOnlyList<Finding> Findings)> HiddenAsync(Run run, int visibleRuns, CancellationToken cancellationToken) =>
        new HiddenRunner(_adapter.Lab, run, _adapter.Log).RunAsync(visibleRuns, cancellationToken);
}

/// <summary>段階4の校正（校正用のビルドを作って回す。検証役と仲裁役は通信の記録を証拠にする）。</summary>
internal sealed class WebCalibration : ICalibration
{
    private readonly WebSocketIOAdapter _adapter;

    public WebCalibration(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public string Stack => "node-socketio-sqlite";

    public Task<IReadOnlyList<SeedCheckResult>> CheckSeedsAsync(Run run, IReadOnlyList<SeedDefinition> seeds, int decks, CancellationToken cancellationToken) =>
        new SeedChecker(_adapter.Lab, run, _adapter.Log).CheckAsync(seeds, cancellationToken, decks);

    public async Task<SeedAuthoringResult> AuthorSeedsAsync(Run run, RoleAgent author, int count, int seed, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(author);
        var workspace = _adapter.Workspace;
        IReadOnlyList<SeedDraft> drafts = author.IsScripted
            ? await MutationSeedAuthor.GenerateAsync(workspace, workspace.AppRepo, count, seed, paths, cancellationToken).ConfigureAwait(false)
            : await new AgentSeedAuthor(_adapter.Lab, run, author).RunAsync(count, cancellationToken).ConfigureAwait(false);
        var checks = await SeedAuthoring.CheckAsync(workspace.AppRepo, drafts, cancellationToken).ConfigureAwait(false);
        var ids = SeedAuthoring.Save(workspace, checks.Where(c => c.Ok).Select(c => c.Draft));
        return new SeedAuthoringResult(checks.Select(c => new SeedAuthoringRow(c.Draft.Kind, c.Draft.Description, c.Ok, c.Detail)).ToList(), ids);
    }

    public Task<CalibrationResult> CalibrateAsync(Run run, IReadOnlyList<SeedDefinition> seeds, IReadOnlyDictionary<string, SeedCheckResult> checks, int realBugs, Func<CancellationToken, Task<IReadOnlyList<Finding>>> explore, CancellationToken cancellationToken) =>
        new Calibrator(_adapter.Lab, run, _adapter.Log).RunAsync(seeds, checks, realBugs, explore, cancellationToken);

    public async Task<CanaryRunResult> CanaryAsync(Run run, int count, int seed, CancellationToken cancellationToken)
    {
        var (results, rate) = await new CanaryRunner(_adapter.Lab, run, _adapter.Log).RunAsync(count, seed, cancellationToken).ConfigureAwait(false);
        return new CanaryRunResult(results, rate, CanaryRunner.MaxGames);
    }

    public Task<VerifierMeasurement> MeasureVerifierAsync(Run run, string calibrationDir, RoleAgent verifier, CancellationToken cancellationToken) =>
        VerifierMeasurer.MeasureAsync(_adapter.Lab, run, calibrationDir, verifier, _adapter.Log, cancellationToken);

    public Task<BlindVerdict> BlindJudgeAsync(Run run, RoleAgent verifier, TrialReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        return BlindVerifier.JudgeAsync(_adapter.Lab, run, verifier, report.RecordsSession, report.RecordsFrom, report.RecordsTo, cancellationToken);
    }

    public Task<ArbiterRuling> ArbitrateAsync(Run run, string target, BlindVerdict claim, TrialReport report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Arbiter.ResolveAsync(_adapter.Lab, run, target, claim, report.RecordsSession, report.RecordsFrom, report.RecordsTo, cancellationToken);
    }
}

/// <summary>段階5の性能（負荷をかけるクライアントのコンテナと、リソースのプロファイル）。</summary>
internal sealed class WebPerformance : IPerformance
{
    private readonly WebSocketIOAdapter _adapter;

    public WebPerformance(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public async Task<PerfSeries> SeriesAsync(Run run, int runs, int games, int concurrency, int seed, CancellationToken cancellationToken)
    {
        var (valid, all, environmentProblem) = await PerfRunner.SeriesAsync(_adapter.Lab, runs, games, concurrency, seed, run, "series", cancellationToken).ConfigureAwait(false);
        return new PerfSeries(
            valid.Count,
            all.Count,
            environmentProblem,
            valid.Select(v => v.P99Ms).ToList(),
            valid.Count == 0 ? null : valid.Max(v => v.ErrorRate),
            valid.Count == 0 ? null : valid.Max(v => v.AppMemoryBeforeMb > 0 ? v.AppMemoryAfterMb / v.AppMemoryBeforeMb : 1),
            all.Where(m => m.State == MeasurementState.Invalid).SelectMany(m => m.Reasons).Distinct(StringComparer.Ordinal).ToList(),
            all.Count(m => m.State == MeasurementState.SloViolation));
    }

    public Task<JsonObject> CapacityAsync(Run run, int maxConcurrency, CancellationToken cancellationToken) =>
        PerfRunner.CapacityAsync(_adapter.Lab, run, maxConcurrency, cancellationToken);
}
