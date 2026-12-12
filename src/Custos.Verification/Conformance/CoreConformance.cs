using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Conformance;
using Custos.Core.Foundations;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Verification.Scenarios;

namespace Custos.Verification.Conformance;

/// <summary>
/// 共通コアの適合テストの項目（設計書 第17.3節。アダプタ適合キットの作業指示書 タスク5）。項目はドライバの報告（事実、制御の結果）と
/// 基盤の観測（DB、ブラウザ、生の記録、管理側の呼び出しの記録）を突き合わせて判定する。プラットフォーム群に固有の項目は基盤が持つ。
/// </summary>
public static class CoreConformance
{
    /// <summary>共通コアの項目。</summary>
    public static IReadOnlyList<IConformanceItem> Items() =>
    [
        new A1Capabilities(),
        new A2ConfigFormat(),
        new A3StateReadable(),
        new A4References(),
        new A5DeclaredCapabilities(),
        new B1Reset(),
        new B2Settle(),
        new B3ClockAndSeed(),
        new B4Reproducible(),
        new B5HonestNoise(),
        new C1UiMatchesState(),
        new C2Screenshots(),
        new C3Logs(),
        new C4Records(),
        new D1JudgesDetect(),
        new D2NoFalsePositive(),
        new F1ProfileApplied(),
        new F2LoadHeadroom(),
        new F3CompareCanaries(),
        new F4Variance(),
    ];
}

/// <summary>
/// 検証環境の適合テスト：共通コアの項目と、基盤の項目を合わせる（項目の ID の順に回す）。わざと壊す確認は、共通コアの壊し方と基盤の壊し方を合わせる。
/// </summary>
public sealed class PlatformConformance : IConformanceSuite
{
    private readonly IPlatform _platform;

    /// <summary>作る。</summary>
    public PlatformConformance(IPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        _platform = platform;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> Breakages => [.. BreakageExpectations.Keys];

    /// <inheritdoc />
    public IReadOnlyDictionary<string, IReadOnlyList<string>> BreakageExpectations
    {
        get
        {
            var merged = new Dictionary<string, IReadOnlyList<string>>(Breaks.CoreExpectations, StringComparer.Ordinal);
            foreach (var (breakage, items) in _platform.Foundation.Conformance.BreakageExpectations)
            {
                merged[breakage] = items;
            }

            return merged;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<IConformanceItem> Items() =>
        [.. CoreConformance.Items().Concat(_platform.Foundation.Conformance.Items()).OrderBy(i => i.Info.Id, StringComparer.Ordinal)];

    /// <inheritdoc />
    public Task PrepareAsync(IReadOnlySet<string> breakage, CancellationToken cancellationToken) =>
        _platform.Foundation.Conformance.PrepareAsync(breakage, cancellationToken);

    /// <inheritdoc />
    public void Attach(ConformanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Add(_platform);
        _platform.Foundation.Conformance.Attach(context);
    }
}

/// <summary>共通コアの項目の共通部分。</summary>
public abstract class CoreItem : IConformanceItem
{
    /// <inheritdoc />
    public abstract ConformanceItemInfo Info { get; }

    /// <inheritdoc />
    public abstract Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken);

    /// <summary>検証環境（基盤とドライバ）。</summary>
    protected static IPlatform PlatformOf(ConformanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Get<IPlatform>();
    }

    /// <summary>合格。</summary>
    protected ItemResult Pass(string summary, IEnumerable<Evidence>? evidence = null, IReadOnlyDictionary<string, string>? data = null) =>
        ItemResult.Passed(Info.Id, summary, evidence, data);

    /// <summary>不合格。</summary>
    protected ItemResult Fail(string summary, IEnumerable<Evidence>? evidence = null, IReadOnlyDictionary<string, string>? data = null) =>
        ItemResult.Failed(Info.Id, summary, evidence, data);

    /// <summary>対象外。</summary>
    protected ItemResult Skip(string summary) => ItemResult.Skipped(Info.Id, summary);

    /// <summary>検証用リポジトリのシナリオを読む（なければ null）。</summary>
    protected static Scenario? LoadScenario(ConformanceContext context, string relative)
    {
        ArgumentNullException.ThrowIfNull(context);
        var path = Path.Combine(context.Workspace.VerifyRepo, "scenarios", relative);
        return File.Exists(path) ? Scenario.Load(path) : null;
    }

    /// <summary>シナリオを実行し、結果を証拠として残す。</summary>
    protected static async Task<ScenarioResult> RunScenarioAsync(ConformanceContext context, Scenario scenario, string evidenceName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(scenario);
        var runner = new ScenarioRunner(PlatformOf(context), context.Run, _ => { });
        var result = await runner.RunAsync(scenario, cancellationToken).ConfigureAwait(false);
        context.Run.WriteJson($"evidence/{evidenceName}.json", result);
        return result;
    }

    /// <summary>証拠の JSON を書いて、その場所を返す。</summary>
    protected static string Write(ConformanceContext context, string name, JsonNode? node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Run.WriteText($"evidence/{name}.json", node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null");
    }

    /// <summary>証拠の場所（実行のディレクトリからの相対パス）。</summary>
    protected static string Rel(ConformanceContext context, string path)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Path.GetRelativePath(context.Run.Dir, path);
    }

    /// <summary>ブラウザ（基盤）。わざと壊す確認の automation_user_agent では、自動操作と分かるユーザーエージェントにする。</summary>
    protected static Task<IAgentSession> BrowserAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return PlatformOf(context).Foundation.BrowserAsync(1, context.IsBroken(Breaks.AutomationUserAgent), cancellationToken);
    }

    /// <summary>利用者側から見たアプリの入口。</summary>
    protected static Uri Entry(ConformanceContext context) =>
        PlatformOf(context).Foundation.PublicUrl ?? throw new CustosException("利用者側から見たアプリの入口がありません");

    /// <summary>
    /// ドライバの制御の報告（管理側の呼び出しの記録の番号）を、基盤の記録と突き合わせる。基盤の記録で状態が 200 でなければ、その理由を返す（一致すれば null）。
    /// </summary>
    protected static string? CrossCheckControl(ConformanceContext context, long? controlSeq, string what)
    {
        if (controlSeq is not { } seq)
        {
            return $"{what}：ドライバが管理側の呼び出しの記録を示していない";
        }

        var call = PlatformOf(context).Foundation.ManagementCalls(seq - 1).FirstOrDefault(c => c.Seq == seq);
        return call == null
            ? $"{what}：基盤の記録に、ドライバが示した呼び出し（{seq.ToString(CultureInfo.InvariantCulture)}）がない"
            : call.Status == 200 ? null : $"{what}：基盤の記録では状態 {call.Status.ToString(CultureInfo.InvariantCulture)}（{call.Method} {call.Path}）";
    }

    /// <summary>数を文字列にする。</summary>
    protected static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
