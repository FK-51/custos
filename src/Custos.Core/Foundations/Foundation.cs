using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Util;

namespace Custos.Core.Foundations;

/// <summary>
/// 共通コアの部品（判定器、検査、AI の役、校正、性能、適合テスト、適合キット）が使うもの（アダプタ適合キットの作業指示書 第4.1節）。
/// プラットフォーム群の基盤（<see cref="Foundation"/>）と、いまのセッションのドライバ（<see cref="Driver"/>）を組み合わせる。
/// 共通コアの部品は、プロトコルの形を直接読まず、ドライバの事実と、基盤の観測（DB、画面、基盤の水準の記録）だけを読む。
/// </summary>
public interface IPlatform
{
    /// <summary>基盤。</summary>
    IFoundation Foundation { get; }

    /// <summary>いまのセッションのドライバ。起動していなければ例外。</summary>
    IDriver Driver { get; }

    /// <summary>
    /// 指定したセッション（記録の置き場所の名前）の事実を読むためのドライバ。過去の試行の証拠を判定し直すときに使う
    /// （いまの検証環境の記録を使うと、別の試行の通信まで判定してしまう）。操作と制御には使えない。
    /// </summary>
    IDriver DriverFor(string session);

    /// <summary>設定。</summary>
    ConfigSet Config { get; }

    /// <summary>場所。</summary>
    Workspace Workspace { get; }

    /// <summary>進み具合を書く。</summary>
    Action<string> Log { get; }
}

/// <summary>
/// プラットフォーム群の基盤（Web 群なら Docker Compose による隔離、記録用のプロキシの生の記録、DB の読み取り、ブラウザ）。
/// 共通コアの部品が基盤から使うものだけを並べる。作り替え（タスク4）で部品を移すたびに、要るものを足す。
/// </summary>
public interface IFoundation
{
    /// <summary>いまのセッションの名前（記録の置き場所の名前）。起動していなければ例外。</summary>
    string SessionId { get; }

    /// <summary>検証環境が起動しているか（セッションがあるか）。</summary>
    bool HasSession { get; }

    /// <summary>いまのビルドの種類（test：テスト用ビルド、production：本番用ビルド）。起動していなければ例外。</summary>
    string BuildKind { get; }

    /// <summary>適合テストの、プラットフォーム群に固有の項目と壊し方。</summary>
    Conformance.IFoundationConformance Conformance { get; }

    /// <summary>プロキシを通さないアプリの入口（わざと壊す確認の bypass_proxy で、利用者が直接つなぐ先）。なければ null。</summary>
    Uri? DirectUrl { get; }

    /// <summary>アプリの DB の表ごとの内容のハッシュ（content：表の名前から内容のハッシュ、tables：表ごとの行数）。</summary>
    Task<JsonObject> DbHashAsync(CancellationToken cancellationToken);

    /// <summary>アプリの出力（toStandardError なら標準エラー）に1行を書く（ログを集める仕組みの確認、判定器の陽性の確認）。</summary>
    Task<IsolatedResult> WriteAppOutputAsync(string line, bool toStandardError, CancellationToken cancellationToken);

    /// <summary>アプリのプロセスを強制的に止める（判定器の陽性の確認：落ちたことの検知）。</summary>
    Task KillAppAsync(CancellationToken cancellationToken);

    /// <summary>管理側からアプリへの呼び出しの記録（通し番号が sinceSeq より後）。ドライバの制御の報告と突き合わせる。</summary>
    IReadOnlyList<ManagementCall> ManagementCalls(long sinceSeq);

    /// <summary>いまのセッションを始めた時刻。起動していなければ例外。</summary>
    DateTimeOffset SessionStartedAt { get; }

    /// <summary>アプリの DB のスキーマ（表、列、外部キー）。</summary>
    Task<Onboarding.DbSchema> ReadSchemaAsync(CancellationToken cancellationToken);

    /// <summary>人間が遊んで観測する間だけ、利用者側の入口（Web なら記録用のプロキシ）を、ホストの 127.0.0.1 の hostPort に公開する。</summary>
    Task ExposeAsync(int hostPort, CancellationToken cancellationToken);

    /// <summary>公開をやめる。</summary>
    Task UnexposeAsync(CancellationToken cancellationToken);

    /// <summary>いまのセッションの、利用者側の通信の生の記録の最後の通し番号（判定の範囲の起点に使う）。</summary>
    long TrafficSeq();

    /// <summary>
    /// 基盤の水準の HTTP のやり取り（要求と応答の組。遮断と注入を含む）。session を省くといまのセッション。
    /// 判定器が読んでよい基盤の記録は、これ（ヘッダー、状態、遮断、注入の名前）だけ。プロトコルの中身はドライバの事実で読む。
    /// </summary>
    IReadOnlyList<HttpExchange> HttpExchanges(long since, long? until, string? session = null);

    /// <summary>アプリのプロセス（コンテナ）の状態。</summary>
    Task<AppProcessState> AppStateAsync(CancellationToken cancellationToken);

    /// <summary>アプリの出力（since より後。null ならすべて）。</summary>
    Task<string> AppLogsAsync(DateTimeOffset? since, CancellationToken cancellationToken);

    /// <summary>アプリの DB の、整合の取れた複製を作り、ホストでの場所を返す（使い終わったら呼び出し側が消す）。</summary>
    Task<string> DbCopyAsync(CancellationToken cancellationToken);

    /// <summary>アプリの DB の複製を作り、複製にだけ SQL を当ててから、ホストでの場所を返す（判定器の陽性の確認。使い終わったら呼び出し側が消す）。</summary>
    Task<string> DbCopyAsync(string apply, CancellationToken cancellationToken);

    /// <summary>読み取り専用の SQL（DB の読み取り）。返り値は columns と rows。</summary>
    Task<JsonObject> QueryAsync(string sql, CancellationToken cancellationToken);

    /// <summary>複数の読み取り専用の SQL を、1つの読み取りトランザクションで読む。返り値は results（それぞれ ok、columns、rows、error）。</summary>
    Task<JsonObject> QueryManyAsync(IReadOnlyList<string> sqls, CancellationToken cancellationToken);

    /// <summary>ブラウザ（画面の操作と読み取り。page.* の RPC）。automationUserAgent は、わざと壊す確認（自動操作を示すユーザーエージェント）。</summary>
    Task<IAgentSession> BrowserAsync(int index, bool automationUserAgent, CancellationToken cancellationToken);

    /// <summary>
    /// 通常のブラウザと同じヘッダー（段階0の指示書 制約5）。ユーザーエージェントは、ブラウザの部品が使う値と同じにする。利用者の接続に付ける。
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> BrowserLikeHeadersAsync(CancellationToken cancellationToken);

    /// <summary>このセッションの侵入のフラグ（なければ null）。</summary>
    string? SecretFlag();

    /// <summary>利用者側から見たアプリの入口（Web なら記録用のプロキシの URL。なければ null）。</summary>
    Uri? PublicUrl { get; }

    /// <summary>
    /// リセットの基盤の分。共通コア（PlatformControl.ResetAsync）が、ドライバのリセットの前（利用者側の接続の片付け）と後（残す異常の有効にし直し）の間に呼ぶ。
    /// 利用者側のブラウザを片付け、アプリを止め、以前の接続を切り、DB をスナップショットに差し替え、アプリを起動し直し、応答するまで待つ。
    /// skipDbReplace は、わざと壊す確認（B-1：DB を戻さない）。
    /// </summary>
    Task RestoreAsync(string snapshot, bool skipDbReplace, CancellationToken cancellationToken);

    /// <summary>いまの DB が、スナップショットと一致するか（表ごとの内容のハッシュ）。返り値は snapshot、matches、mismatched_tables、tables。</summary>
    Task<JsonObject> CompareSnapshotAsync(string snapshot, CancellationToken cancellationToken);

    /// <summary>DB のファイルの様子（変わったかを比べる文字列）。共通コアの完了待ちが、ドライバの通信の動きと合わせて使う。</summary>
    Task<string> DbStampAsync(CancellationToken cancellationToken);

    /// <summary>検証環境を起動し直す（校正：校正用バグを当てたアプリの複製のビルド、パッチなしのビルドへの戻し）。</summary>
    Task UpAsync(FoundationUp options, CancellationToken cancellationToken);

    /// <summary>校正用ビルド（配備できないビルド）のイメージを消す。消した数を返す。</summary>
    Task<int> RemoveCalibrationBuildsAsync(CancellationToken cancellationToken);

    /// <summary>管理側から、アプリのコンテナの port に HTTP の要求を送る（適合キットの題材の制御の口）。返り値は状態と本文。</summary>
    Task<(int Status, string Body)> RequestAppAsync(int port, string method, string path, string? body, CancellationToken cancellationToken);

    /// <summary>
    /// 生の通信の記録の目録（sinceSeq より後。中身のある記録だけ：要求、応答、WebSocket の枠）。アダプタの常時の自己検査（custos adapter coverage）が、
    /// ドライバが事実にできた割合を数えるのに使う。
    /// </summary>
    IReadOnlyList<TrafficRecordInfo> TrafficIndex(long sinceSeq);

    /// <summary>完了待ちが返ったことを残す（アダプタの常時の自己検査：返った直後に生の記録に出来事が出た回数を数える）。</summary>
    void RecordSettle(SettleNote note);

    /// <summary>残した完了待ち（このセッションのもの）。</summary>
    IReadOnlyList<SettleNote> Settles();

    /// <summary>
    /// 生の通信の記録で、sinceSeq より後に、利用者の側からアプリへ転送した本文（HTTP の要求の本文か、WebSocket のメッセージ）に text が含まれるか
    /// （適合キットの操作の正しさ：ドライバが壊れた形を本当に送ったか）。
    /// </summary>
    bool ForwardedToApp(string text, long sinceSeq);

    /// <summary>基盤が注入した異常（規則の名前）が、生の通信の記録で sinceSeq より後に何回当たったか。</summary>
    int InjectedCount(string rule, long sinceSeq);

    /// <summary>スナップショットを取る。</summary>
    Task<SnapshotInfo> SnapshotSaveAsync(string name, bool overwrite, CancellationToken cancellationToken);

    /// <summary>利用者側の接続を、すべて切る（切断の注入）。</summary>
    Task DropConnectionsAsync();

    /// <summary>基盤で注入する異常の規則を置き換える（遅延、エラーの応答、切断、CSS の差し込み）。</summary>
    Task SetFaultRulesAsync(JsonArray rules, CancellationToken cancellationToken);

    /// <summary>アプリを再起動し、応答するまで待つ。</summary>
    Task RestartAppAsync(CancellationToken cancellationToken);

    /// <summary>AI の役を動かす、隔離された場所（サンドボックス）。</summary>
    IAgentSandbox Sandbox { get; }

    /// <summary>性能の計測で使う、基盤の観測と操作。</summary>
    IPerformanceHost Performance { get; }

    /// <summary>アプリの実行環境（コンテナ）の中でコマンドを動かす（手のログの再生）。stdin を渡す。</summary>
    Task<IsolatedResult> ExecInAppAsync(IReadOnlyList<string> command, string? stdin, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// ネットワークのない使い捨ての環境で、フレームワークの道具を動かす（参照モデル）。image は土台のイメージの名前（deploy/base-images.json の node など）、
    /// readOnlyMounts はホストの場所から中の場所（読むだけ）。
    /// </summary>
    Task<IsolatedResult> RunIsolatedAsync(string image, IReadOnlyDictionary<string, string> readOnlyMounts, string entrypoint, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// 性能の計測で使う、基盤の観測と操作（設計書 第23章）。Web 群では、コンテナの cgroup、/proc、tc、docker update。
/// 計測の妥当性の判断（基準ワークロードのずれ、スワップ、CPU の横取り）と統計は、共通コアが行う。
/// </summary>
public interface IPerformanceHost
{
    /// <summary>いまの資源のプロファイルの名前（なければ null）。</summary>
    string? Profile { get; }

    /// <summary>基準ワークロード（決まった小さな計算）の所要時間（ミリ秒）。動かなければ 0。</summary>
    Task<double> ReferenceWorkloadMsAsync(CancellationToken cancellationToken);

    /// <summary>アプリが使っているメモリ（MB）。読めなければ 0。</summary>
    Task<double> AppMemoryMbAsync(CancellationToken cancellationToken);

    /// <summary>ホストの CPU の時間の累計と、そのうち横取りされた分（読めなければ 0, 0）。</summary>
    Task<(long Total, long Steal)> CpuStatAsync(CancellationToken cancellationToken);

    /// <summary>ホストのスワップの出し入れの累計（ページ数）。</summary>
    Task<long> SwapActivityAsync(CancellationToken cancellationToken);

    /// <summary>アプリから見える資源の制限（cgroup の cpuset、memory.max、cpu.max を | で区切ったもの）と、ネットワークの条件（tc qdisc の出力）。</summary>
    Task<ProfileReadings> ReadProfileAsync(CancellationToken cancellationToken);

    /// <summary>負荷を出す側の CPU の割り当て（cpuset。なければ空）。</summary>
    Task<string> LoadCpusetAsync(CancellationToken cancellationToken);

    /// <summary>負荷を出す側の CPU の割り当てを変える。</summary>
    Task SetLoadCpusetAsync(string cpuset, CancellationToken cancellationToken);

    /// <summary>ホストの CPU の数。</summary>
    Task<int> HostCpuCountAsync(CancellationToken cancellationToken);
}

/// <summary>管理側からアプリへの呼び出しの記録（<see cref="IFoundation.ManagementCalls"/>）。Port は control（アプリの中の部品）か app（アプリの口）。</summary>
public sealed record ManagementCall(long Seq, string Port, string Method, string Path, int Status);

/// <summary>資源の制限の読み取り（<see cref="IPerformanceHost.ReadProfileAsync"/>）。</summary>
public sealed record ProfileReadings(string Cgroup, string Tc);

/// <summary>
/// 検証環境の起動の指定。Build はビルドの種類（test：テスト用ビルド）、AppSource はアプリの複製の場所（null なら対象アプリのリポジトリ）、
/// Kit は適合キットの題材を動かすときだけの設定（真実の記録の置き場所、題材の制御の口、題材に渡す環境変数）。
/// </summary>
/// <summary>
/// 生の通信の記録の1件の目録。Kind は記録の種類（Web は http_request、http_response、ws_message）、Bytes は中身のバイト数、
/// Method は要求の方法（応答なら、対応する要求の方法）、ContentType は中身の種類（HTTP の Content-Type。分からなければ null）。
/// </summary>
public sealed record TrafficRecordInfo(long Seq, DateTimeOffset At, string Kind, long Bytes, string? Method = null, string? ContentType = null, bool ToApp = false);

/// <summary>完了待ちが返ったときの記録。LastRawSeq は返ったときの生の通信の記録の通し番号。</summary>
public sealed record SettleNote(DateTimeOffset At, long LastRawSeq, bool Settled);

public sealed record FoundationUp(string Build, bool Egress, string? AppSource = null, KitSubjectMount? Kit = null);

/// <summary>適合キットの題材を動かすときの設定（kit/spec/truth-log.md）。TruthDir は管理側の置き場所で、アプリのコンテナにだけマウントする。</summary>
public sealed record KitSubjectMount(string TruthDir, int ControlPort, IReadOnlyDictionary<string, string> Environment);

/// <summary>基盤で動かしたコマンドの結果。</summary>
public sealed record IsolatedResult(bool Succeeded, string StandardOutput, string StandardError);

/// <summary>
/// AI の役を動かす、隔離された場所（設計書 第12.6節）。基盤が用意する（Web 群では Compose のサンドボックスのコンテナと出口のプロキシ）。
/// 役の起動（エージェントごとの引数、認証、出力の読み方）は共通コアが受け持ち、ここはコマンドを隔離して動かす口だけを持つ。
/// </summary>
public interface IAgentSandbox
{
    /// <summary>使えない理由（設定でサンドボックスを使っていない）。使えれば null。</summary>
    string? Unavailable();

    /// <summary>作業用の複製の、管理側（ホスト）から見た場所。サンドボックスの中では <see cref="SandboxCommand.Workspace"/>。</summary>
    string WorkspaceDir { get; }

    /// <summary>外（モデルの API）への出口が使えない理由。使えれば null。</summary>
    Task<string?> EgressUnavailableAsync(CancellationToken cancellationToken);

    /// <summary>役を動かす利用者（作業用の複製に書き込める利用者）。null ならサンドボックスの既定。</summary>
    Task<string?> UserAsync(CancellationToken cancellationToken);

    /// <summary>コマンドがサンドボックスに入っているか。</summary>
    Task<bool> HasCommandAsync(string executable, CancellationToken cancellationToken);

    /// <summary>
    /// コマンドを動かす。secrets は起動したプロセスにだけ渡す環境変数（command.Environment には名前だけを書く）。
    /// stdin を渡すときは command.Input を true にする。
    /// </summary>
    Task<ProcessResult> RunAsync(SandboxCommand command, IReadOnlyDictionary<string, string?> secrets, string? stdin, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>基盤での実際のコマンドライン（記録と確認のため。秘密の値は含まない）。</summary>
    IReadOnlyList<string> CommandLine(SandboxCommand command);

    /// <summary>サンドボックスから、判定器と検証設定に書き込めないことの確認（設計書 第27.2節の段階3の完了の条件）。</summary>
    Task<JsonObject> WriteCheckAsync(CancellationToken cancellationToken);
}

/// <summary>
/// サンドボックスで動かすコマンド。User は利用者（<see cref="IAgentSandbox.UserAsync"/>）、Environment は環境変数（"名前" なら秘密から渡す、"名前=値" ならその値）、
/// WorkingDirectory は中での作業の場所、Arguments はコマンドと引数。Egress なら出口のプロキシを通す。Input なら標準入力を渡す。
/// </summary>
/// <summary>
/// 適合キットの作成役のサンドボックス（検証環境の外に立てる。作業場所だけをマウントし、出口はモデルの API だけ）。
/// 実装は基盤（Web 群は Custos.Web.Agents.AuthoringSandbox）。
/// </summary>
public interface IAuthoringSandbox : IAgentSandbox, IAsyncDisposable
{
    /// <summary>起動する。</summary>
    Task StartAsync(CancellationToken cancellationToken);

    /// <summary>隔離の確認（マウント、守る場所が見えないこと、作業場所の指示のファイル、出口）。結果の ok と problems。</summary>
    Task<System.Text.Json.Nodes.JsonObject> IsolationCheckAsync(IReadOnlyList<string> protectedRoots, IReadOnlyList<string> probePaths, CancellationToken cancellationToken);
}

public sealed record SandboxCommand(string? User, IReadOnlyList<string> Environment, string? WorkingDirectory, IReadOnlyList<string> Arguments, bool Egress, bool Input)
{
    /// <summary>サンドボックスの中の、作業用の複製の場所。</summary>
    public const string Workspace = "/workspace";
}

/// <summary>基盤の部品（コンテナの中の部品など）との RPC の口。</summary>
public interface IAgentSession
{
    /// <summary>メソッドを呼ぶ。</summary>
    Task<JsonNode?> CallAsync(string method, JsonObject parameters, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>メソッドを呼び、結果をオブジェクトとして受け取る。</summary>
    Task<JsonObject> CallObjectAsync(string method, JsonObject parameters, TimeSpan? timeout = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// 基盤の水準の HTTP のやり取り。Seq は応答（遮断や注入なら、その記録）の生の記録の通し番号。
/// RequestHeaders は受け取ったまま、ForwardedHeaders はアプリへ転送したもの（null なら転送していない）。
/// </summary>
public sealed record HttpExchange(
    long Seq,
    DateTimeOffset At,
    string Client,
    string Method,
    string Target,
    int Status,
    bool Blocked,
    string? Injected,
    string? RequestHeaders,
    string? ForwardedHeaders,
    string? ResponseHeaders);

/// <summary>アプリのプロセス（コンテナ）の状態。StartedAt はいまのプロセスが始まった時刻（再起動の検出に使う）。</summary>
public sealed record AppProcessState(
    bool Running,
    string? StartedAt,
    int RestartCount,
    int? ExitCode,
    bool OomKilled,
    string? Status);
