using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Calibration;
using Custos.Core.Config;
using Custos.Core.Conformance;
using Custos.Core.Drivers;
using Custos.Core.Judging;
using Custos.Core.Results;
using Custos.Core.Scenarios;

namespace Custos.Core.Adapters;

/// <summary>
/// プラットフォームアダプタ（設計書 第12.2節の層、第14章の契約）。エンジンや実行環境ごとの接続部分で、
/// コマンド（共通コア）は、この契約だけを通して検証環境を動かす。どのアダプタを使うかは、設定（app.yaml の adapter）で決まる。
/// 検証環境と適合テストは、どのアダプタにも要る。ほかの能力は、対応しなければ null を返す（第14.3節「能力を宣言させる」）。
/// 結果（<see cref="Run"/>）を作って封をすること、登録簿への登録、表示は呼び出し側が行う。アダプタは、渡された結果のディレクトリに証拠を書く。
/// </summary>
public interface IPlatformAdapter : IAsyncDisposable
{
    /// <summary>名前（app.yaml の adapter に書く値。例：web-socketio）。</summary>
    string Name { get; }

    /// <summary>検証環境（ライフサイクル、観測、操作。第14.1節）。</summary>
    IVerificationEnvironment Environment { get; }

    /// <summary>
    /// 共通コアの部品が使う検証環境（基盤とドライバ）。適合テストは共通コアが、この上で組み立てる（アダプタは適合テストを持たない。
    /// アダプタ適合キットの作業指示書 タスク5）。
    /// </summary>
    Foundations.IPlatform Platform { get; }

    /// <summary>段階1の機械判定。対応しなければ null。</summary>
    IMachineJudging? Judging { get; }

    /// <summary>段階2の再現性。対応しなければ null。</summary>
    IReproduction? Reproduction { get; }

    /// <summary>段階3の AI の役（探索役、修正役、隠しシナリオ）。対応しなければ null。</summary>
    IAgentRoles? Agents { get; }

    /// <summary>段階4の校正（校正用バグ、カナリア、検証役と仲裁役）。対応しなければ null。</summary>
    ICalibration? Calibration { get; }

    /// <summary>段階5の性能。対応しなければ null。</summary>
    IPerformance? Performance { get; }

    /// <summary>最初の繋ぎ込みを軽くする部品（観測、DB のスキーマ、観測の記録。設計書 第24.9〜24.11節）。対応しなければ null。</summary>
    IOnboarding? Onboarding => null;

    /// <summary>
    /// いまのセッションのドライバ（アダプタ適合キットの作業指示書 第4.1節）。基盤とドライバに分けたアダプタだけが返す。
    /// 起動していなければ null。作り替えの間は、この窓口（IPlatformAdapter）の中で基盤とドライバを呼ぶ（タスク3の4）。
    /// </summary>
    IDriver? Driver => null;
}

/// <summary>
/// 作り替えの間だけの確かめ（アダプタ適合キットの作業指示書 タスク3）：ドライバが生の記録から作った事実と、
/// いままでの記録（events.jsonl。記録用のプロキシの中で解いたもの）を比べる。読み手が事実に移り終えたら外す。
/// </summary>
public interface IFactsDiagnostics
{
    /// <summary>
    /// セッション（null ならいまのセッション）の、通し番号が since より後の事実（1件1行）。check なら、いままでの記録と比べた結果を最後に足す。
    /// </summary>
    IReadOnlyList<string> Facts(long since, bool check, string? session = null);
}

/// <summary>
/// 最初の繋ぎ込み（設計書 第24.10節、第24.11節）：アプリを動かして通信を記録し（観測）、下書きと宣言なしで回る検査の材料を渡す。
/// </summary>
public interface IOnboarding
{
    /// <summary>機械的に押す観測（clicker）。乱数の種から決まる順で、二人分の画面のボタンを押す。</summary>
    Task<Onboarding.Observation> ObserveClickerAsync(long seed, TimeSpan duration, int maxSteps, CancellationToken cancellationToken);

    /// <summary>人間が遊ぶ観測（human）。観測の間だけ、記録用のプロキシをホストの 127.0.0.1 に公開する。waitForEnd に公開した URL を渡す。</summary>
    Task<Onboarding.Observation> ObserveHumanAsync(Func<Uri, CancellationToken, Task> waitForEnd, CancellationToken cancellationToken);

    /// <summary>観測の要約（イベントの種類ごとの数、接続の数、対局の始まりと終わりの数の推定）。</summary>
    string Summarize(Onboarding.Observation observation);

    /// <summary>観測の記録を、プラットフォームに依らない形で読む。</summary>
    IReadOnlyList<Onboarding.ObservedMessage> Messages(Onboarding.Observation observation);

    /// <summary>DB のスキーマ。起動中なら読み、そうでなければ最後に読んだもの（&lt;data&gt;/generated/db-schema.json）。どちらもなければ null。</summary>
    Task<Onboarding.DbSchema?> SchemaAsync(CancellationToken cancellationToken);

    /// <summary>AI が遊ぶ観測（設定作成役。画面だけを見せる）。</summary>
    Task<Onboarding.Observation> ObserveAiAsync(Run run, RoleAgent agent, TimeSpan duration, int maxSteps, CancellationToken cancellationToken);

    /// <summary>
    /// 設定作成役を動かす（設計書 第12.6節の起動の手順。見せる範囲は役割の表のとおり）。readCode ならアプリのコードを読ませる（読むだけ）。
    /// 代役（scripted）なら AI を使わず、Output も Error も null を返す（呼び出し側が決まった出力を使う）。
    /// </summary>
    Task<(JsonObject? Output, string? Error)> ConfigAuthorAsync(Run run, RoleAgent agent, string task, string prompt, string schema, bool readCode, CancellationToken cancellationToken);

    /// <summary>DB の値の実態（NOT NULL の実態、連番の欠け）。起動していなければ空。下書きの構造の不変条件に使う。</summary>
    Task<(IReadOnlyList<Onboarding.ColumnStats> Columns, IReadOnlyList<Onboarding.SequenceStats> Sequences)> DbStatsAsync(Onboarding.DbSchema schema, CancellationToken cancellationToken);

    /// <summary>宣言なしで回る検査（設計書 第24.11節）を、観測の記録に回す。起動中なら DB の構造の検査も行う。</summary>
    Task<IReadOnlyList<Finding>> UndeclaredChecksAsync(Run run, IReadOnlyList<Onboarding.Observation> observations, CancellationToken cancellationToken);
}

/// <summary>検証環境（第14.1節のライフサイクル・観測・操作、第16章）。</summary>
public interface IVerificationEnvironment
{
    /// <summary>起動中の検証環境。起動していなければ null。</summary>
    EnvironmentInfo? Current { get; }

    /// <summary>直接呼べる部品の名前（custos call）。</summary>
    IReadOnlyList<string> Components { get; }

    /// <summary>起動する（起動中なら、選択に合わせて作り直す）。</summary>
    Task<EnvironmentInfo> UpAsync(EnvironmentOptions options, CancellationToken cancellationToken);

    /// <summary>片付ける。</summary>
    Task DownAsync(CancellationToken cancellationToken);

    /// <summary>部品の状態と通信の記録の動き（custos status）。起動していなければ例外。</summary>
    Task<JsonObject> StatusAsync(CancellationToken cancellationToken);

    /// <summary>通信と状態の更新が止まるまで待つ。</summary>
    Task<SettleResult> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>スナップショットを取る。</summary>
    Task<SnapshotInfo> SnapshotSaveAsync(string name, bool overwrite, CancellationToken cancellationToken);

    /// <summary>取ってあるスナップショット（名前の順）。</summary>
    IReadOnlyList<SnapshotInfo> Snapshots();

    /// <summary>スナップショットの状態に戻す。返り値の matches が true なら、戻した状態がスナップショットと一致した。</summary>
    Task<JsonObject> ResetAsync(string snapshot, CancellationToken cancellationToken);

    /// <summary>シナリオを実行する（利用者の操作と管理側の操作。第14.1節の操作）。run を渡すと、証拠をその結果のディレクトリに書く。</summary>
    Task<ScenarioResult> RunScenarioAsync(Run? run, Scenario scenario, CancellationToken cancellationToken);

    /// <summary>状態を読む（state.yaml のキー）。page は、画面から読むキーのページ。</summary>
    Task<StateReport> ReadStateAsync(IReadOnlyList<StateKey> keys, string page, CancellationToken cancellationToken);

    /// <summary>通信の記録を、1件1行の表示にする（custos record show）。</summary>
    IEnumerable<string> FormatRecords(RecordQuery query);

    /// <summary>アプリの標準出力と標準エラー出力。</summary>
    Task<string> AppLogsAsync(CancellationToken cancellationToken);

    /// <summary>部品を直接呼ぶ（調べもの用。部品は <see cref="Components"/> のどれか）。</summary>
    Task<JsonNode?> CallAsync(string component, string method, JsonObject parameters, CancellationToken cancellationToken);
}

/// <summary>適合テスト（第14.3節、第17章）。検証環境が検証環境として機能しているかを、結果を信用する前に確かめる。</summary>
public interface IConformanceSuite
{
    /// <summary>わざと壊す確認（段階0の指示書 第5.2節）の壊し方の名前。</summary>
    IReadOnlyList<string> Breakages { get; }

    /// <summary>壊し方ごとに、不合格になるべき項目。</summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>> BreakageExpectations { get; }

    /// <summary>項目の一覧。</summary>
    IReadOnlyList<IConformanceItem> Items();

    /// <summary>壊し方に合わせて検証環境を作り直す（作り直しが要る壊し方が、いまの環境と違うときだけ）。</summary>
    Task PrepareAsync(IReadOnlySet<string> breakage, CancellationToken cancellationToken);

    /// <summary>項目が使うもの（検証環境など）を、文脈に入れる。</summary>
    void Attach(ConformanceContext context);
}

/// <summary>段階1の機械判定（第15章、第25章、第26.7節）。</summary>
public interface IMachineJudging
{
    /// <summary>いまの状態を、汎用の判定と不変条件で判定する。scenario を渡すと、実行してから判定する。since は通信の記録の起点（seq）。</summary>
    Task<JudgingResult> JudgeAsync(Run run, long since, Scenario? scenario, CancellationToken cancellationToken);

    /// <summary>相手役のボットで対局を回し、判定する。reset なら対局ごとに初期状態に戻す。</summary>
    Task<JudgingResult> BotPlayAsync(Run run, int games, int seed, bool reset, CancellationToken cancellationToken);

    /// <summary>イベントのファジング（第26.7節）。events が空ならすべてのイベント。</summary>
    Task<IReadOnlyList<Finding>> FuzzAsync(Run run, IReadOnlyList<string> events, int rounds, int seed, CancellationToken cancellationToken);

    /// <summary>状態遷移と選択肢の検査（第25.4節）。</summary>
    Task<IReadOnlyList<Finding>> PhasesAsync(Run run, CancellationToken cancellationToken);

    /// <summary>宣言と実態のずれの検査（第15.4節）。</summary>
    Task<IReadOnlyList<Finding>> AuthorityAsync(Run run, CancellationToken cancellationToken);

    /// <summary>隠し情報と秘密の値、表示される入力、席の乗っ取りの検査（第25.5〜25.7節）。</summary>
    Task<IReadOnlyList<Finding>> SecretsAsync(Run run, CancellationToken cancellationToken);

    /// <summary>手のログを参照モデルで再生し、写しと比べる（第25.9節）。game を省くと、記録にあるすべての対局。</summary>
    Task<(JsonObject Summary, IReadOnlyList<Finding> Findings)> ReferenceAsync(Run run, string? game, CancellationToken cancellationToken);

    /// <summary>依存ライブラリと静的解析（対象アプリのリポジトリを見る）。</summary>
    IReadOnlyList<Finding> StaticChecks(Run run);
}

/// <summary>段階2の再現性（第22章、第25.8節、第26.5節）。</summary>
public interface IReproduction
{
    /// <summary>手のログからの再生（一致の検査）。</summary>
    Task<IReadOnlyList<Finding>> ReplayAsync(Run run, string? game, CancellationToken cancellationToken);

    /// <summary>決定性の等級を測る（第22.7節）。測定は結果のディレクトリに書く。scenario を省くと、決まったシナリオ。</summary>
    Task<JudgingResult> DeterminismAsync(Run run, int runs, string? scenario, CancellationToken cancellationToken);

    /// <summary>制限時間の検査（時間切れと着手を同時に）。</summary>
    Task<IReadOnlyList<Finding>> TimeAsync(Run run, CancellationToken cancellationToken);

    /// <summary>切断・再接続・再起動の注入。</summary>
    Task<IReadOnlyList<Finding>> DisruptionAsync(Run run, CancellationToken cancellationToken);
}

/// <summary>段階3の AI の役（第2.4節、第12.6節、第21.10節）。</summary>
public interface IAgentRoles
{
    /// <summary>AI のエージェント（agent は AgentNames.Ai のどれか）を起動できない理由。起動できれば null。</summary>
    string? AgentUnavailable(string agent);

    /// <summary>探索役を作る。explorer.Role は役（explorer、attacker）、explorer.Agent は scripted（代役）か AI のエージェント。</summary>
    IExplorer CreateExplorer(Run run, RoleAgent explorer);

    /// <summary>レポートの機械チェックを作る。</summary>
    IReportChecker CreateReportChecker(LedgerDefinition definition, IReadOnlyList<LedgerEntry> ledger);

    /// <summary>
    /// 探索・判定・修正のループを回す。探索役と修正役には、別々のエージェントを割り当てられる。
    /// commit は修正をコミットする処理（バグの ID、修正の説明 → コミット。止められたら null）、
    /// registerFindings は見つけたものを登録簿に入れる処理（所見、見つけた者 → 指紋、バグの ID、新規か）。どちらも呼び出し側が持つ。
    /// </summary>
    Task<IReadOnlyList<LoopIteration>> LoopAsync(
        Run run,
        int iterations,
        int targets,
        RoleAgent explorer,
        RoleAgent fixer,
        Func<string, string, CancellationToken, Task<string?>> commit,
        Func<IEnumerable<Finding>, string, IReadOnlyList<(string Fingerprint, string BugId, bool Created)>> registerFindings,
        CancellationToken cancellationToken);

    /// <summary>修正役に直させる。直したら、作業用の複製に差分が残る（コミットは呼び出し側が行う）。</summary>
    Task<(bool Changed, string Detail)> ProposeFixAsync(Run run, RoleAgent fixer, string bugId, string reproduction, CancellationToken cancellationToken);

    /// <summary>作業用の複製を、対象アプリのリポジトリのいまの HEAD にそろえる（変更と追跡していないファイルを消す）。</summary>
    Task ResetFixWorkspaceAsync(CancellationToken cancellationToken);

    /// <summary>隠しシナリオを回し、見えるシナリオの失敗率と比べる（リリース判定のときだけ）。</summary>
    Task<(JsonObject Summary, IReadOnlyList<Finding> Findings)> HiddenAsync(Run run, int visibleRuns, CancellationToken cancellationToken);
}

/// <summary>段階4の校正（第7章、第19章、第21.2節、第21.5節）。</summary>
public interface ICalibration
{
    /// <summary>共有する補正値（calibration/shared-corrections.json）で、この構成を指す名前。</summary>
    string Stack { get; }

    /// <summary>校正用バグの品質チェック（第19.5節）と層の割り当て（第19.11節）。decks は試す山札の数。</summary>
    Task<IReadOnlyList<SeedCheckResult>> CheckSeedsAsync(Run run, IReadOnlyList<SeedDefinition> seeds, int decks, CancellationToken cancellationToken);

    /// <summary>シード作成役で校正用バグを作り、確かめ、使えるものを seeds/ に置く（第19.8節）。</summary>
    Task<SeedAuthoringResult> AuthorSeedsAsync(Run run, RoleAgent author, int count, int seed, IReadOnlyList<string> paths, CancellationToken cancellationToken);

    /// <summary>校正（検出率の測定）。explore は、パッチなしと校正用バグごとに呼ぶ探索。</summary>
    Task<CalibrationResult> CalibrateAsync(Run run, IReadOnlyList<SeedDefinition> seeds, IReadOnlyDictionary<string, SeedCheckResult> checks, int realBugs, Func<CancellationToken, Task<IReadOnlyList<Finding>>> explore, CancellationToken cancellationToken);

    /// <summary>毎ループのカナリア（第19.7節）。</summary>
    Task<CanaryRunResult> CanaryAsync(Run run, int count, int seed, CancellationToken cancellationToken);

    /// <summary>検証役の感度を測る（第21.2節）。calibrationDir は校正の結果のディレクトリ。</summary>
    Task<VerifierMeasurement> MeasureVerifierAsync(Run run, string calibrationDir, RoleAgent verifier, CancellationToken cancellationToken);

    /// <summary>結論を伏せて、レポートの証拠（通信の記録の範囲）だけで判定し直す（抜き取りの検証役。第21章）。</summary>
    Task<BlindVerdict> BlindJudgeAsync(Run run, RoleAgent verifier, TrialReport report, CancellationToken cancellationToken);

    /// <summary>検証役が「誤り」と言ったものを、仲裁役（agents.yaml の arbiter）が記録とルールで確かめる（第21.5節の4）。target は確認対象の ID。</summary>
    Task<ArbiterRuling> ArbitrateAsync(Run run, string target, BlindVerdict claim, TrialReport report, CancellationToken cancellationToken);
}

/// <summary>段階5の性能（第13章、第23章、第26.4節）。</summary>
public interface IPerformance
{
    /// <summary>負荷をかけて runs 回計測する（妥当性チェック付き。第23.1節）。計測は結果のディレクトリに書く。</summary>
    Task<PerfSeries> SeriesAsync(Run run, int runs, int games, int concurrency, int seed, CancellationToken cancellationToken);

    /// <summary>基準を守れる最大の同時対局数（第26.4節）。</summary>
    Task<JsonObject> CapacityAsync(Run run, int maxConcurrency, CancellationToken cancellationToken);
}
