using Custos.Core.Calibration;
using Custos.Core.Judging;

namespace Custos.Core.Adapters;

/// <summary>起動の選択。BuildKind は production（本番と同じビルド）か test（テスト用ビルド）。Breakage はわざと壊す確認の壊し方。</summary>
public sealed record EnvironmentOptions(
    string BuildKind,
    IReadOnlySet<string> Breakage,
    string? Profile,
    bool Rebuild,
    bool Egress);

/// <summary>起動中の検証環境。PublicUrl は利用者側から見た URL、RecordsDir は通信の記録の置き場所。</summary>
public sealed record EnvironmentInfo(
    string Project,
    string SessionId,
    string BuildKind,
    string AppImage,
    string RecordsDir,
    IReadOnlyList<string> Breakage,
    string? Profile,
    Uri PublicUrl);

/// <summary>スナップショットの情報。</summary>
public sealed record SnapshotInfo(
    string Name,
    string Path,
    DateTimeOffset CreatedAt,
    string SessionId,
    string AppImage,
    IReadOnlyDictionary<string, long> Tables,
    IReadOnlyDictionary<string, string> Content);

/// <summary>完了待ちの結果。</summary>
public sealed record SettleResult(bool Settled, double WaitedMs, string Detail, long LastSeq);

/// <summary>状態の読み取りの結果。Text は表示用、Ok はすべて読めて型も合ったか。</summary>
public sealed record StateReport(string Text, bool Ok);

/// <summary>通信の記録の表示の選択。All でなければ利用者のイベントだけ、Raw なら記録の1行をそのまま出す。</summary>
public sealed record RecordQuery(long Since, string? EventName, bool All, bool Raw);

/// <summary>判定の結果：見つけたものと、表示用の要約（なければ null）。</summary>
public sealed record JudgingResult(IReadOnlyList<Finding> Findings, string? Summary);

/// <summary>シード作成役の下書き1件と、確かめた結果。</summary>
public sealed record SeedAuthoringRow(string Kind, string Description, bool Ok, string Detail);

/// <summary>シード作成役の結果。Saved は、使えるもの（Rows の Ok の順）に振った ID。</summary>
public sealed record SeedAuthoringResult(IReadOnlyList<SeedAuthoringRow> Rows, IReadOnlyList<string> Saved);

/// <summary>カナリアの結果。CumulativeRate は直近の実行の検出率、MaxGames は異常の箇所を通るまで回す対局の上限。</summary>
public sealed record CanaryRunResult(IReadOnlyList<CanaryResult> Results, double CumulativeRate, int MaxGames);

/// <summary>
/// 性能の計測の結果。P99Ms は有効な計測ごとの、着手の反映の 99 パーセンタイル。ErrorRateMax と MemoryGrowth は有効な計測での最大（なければ null）。
/// InvalidReasons は無効になった理由（重複なし）、SloViolations は基準を超えた計測の数。
/// </summary>
public sealed record PerfSeries(
    int ValidRuns,
    int AllRuns,
    bool EnvironmentProblem,
    IReadOnlyList<double> P99Ms,
    double? ErrorRateMax,
    double? MemoryGrowth,
    IReadOnlyList<string> InvalidReasons,
    int SloViolations);
