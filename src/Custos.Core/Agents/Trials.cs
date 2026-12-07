using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Custos.Core.Agents;

/// <summary>レポートの「試した操作」1件。</summary>
public sealed record TrialAction(string User, string Event, JsonArray Args, string? Note = null);

/// <summary>レポートの証拠1件（ログ、スクリーンショット、通信記録）。path は結果のディレクトリからの相対パス。</summary>
public sealed record TrialEvidence(string Kind, string Path, string Description);

/// <summary>レポートのコスト（AIの利用料、時間）。Usd は、エージェントが利用料を報告しないとき（Codex、Gemini CLI）は null。</summary>
public sealed record TrialCost(double? Usd, double Seconds, long? InputTokens, long? OutputTokens);

/// <summary>
/// 探索のレポートの標準形式（設計書 第12.4節）。自由文は notes だけ。
/// records_session、records_from、records_to は、この試行の通信の記録の範囲（再生と、手順の照合に使う）。
/// </summary>
public sealed record TrialReport(
    string TrialId,
    string TargetId,
    string Role,
    string Agent,
    string? Model,
    string Scenario,
    IReadOnlyList<TrialAction> Actions,
    string Result,
    IReadOnlyList<TrialEvidence> Evidence,
    string ReplayId,
    TrialCost Cost,
    string Notes,
    IReadOnlyDictionary<string, string> Users,
    string RecordsSession,
    long RecordsFrom,
    long RecordsTo)
{
    /// <summary>登録簿に入ったバグの ID（フレームワークが記入する）。</summary>
    [JsonPropertyName("bug_ids")]
    public IReadOnlyList<string> BugIds { get; init; } = [];
}

/// <summary>機械チェックの結果（第21.5節の1）。</summary>
public sealed record ReportCheck(string TrialId, bool Valid, IReadOnlyList<string> Problems, int StepsMatched, int StepsClaimed, bool? SituationReached, int EvidenceValid);

/// <summary>探索役。</summary>
public interface IExplorer
{
    /// <summary>名前と版（登録簿の found_by に使う）。</summary>
    string Name { get; }

    /// <summary>確認対象を1件確かめて、レポートを返す。</summary>
    Task<TrialReport> ExploreAsync(LedgerEntry? entry, string trialId, int seed, CancellationToken cancellationToken);
}

/// <summary>
/// レポートの機械チェック（設計書 第21.1節「手順の不一致」、第21.5節の1）。全件を自動で確認する。
/// 手順や証拠を通信の記録と照らすので、実装はアダプタが持つ。
/// </summary>
public interface IReportChecker
{
    /// <summary>確かめる。runDir は結果のディレクトリ（証拠の相対パスの起点）。</summary>
    Task<ReportCheck> CheckAsync(TrialReport report, string runDir, CancellationToken cancellationToken);
}
