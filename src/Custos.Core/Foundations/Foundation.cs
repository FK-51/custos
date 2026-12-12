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

    /// <summary>読み取り専用の SQL（DB の読み取り）。返り値は columns と rows。</summary>
    Task<JsonObject> QueryAsync(string sql, CancellationToken cancellationToken);

    /// <summary>複数の読み取り専用の SQL を、1つの読み取りトランザクションで読む。返り値は results（それぞれ ok、columns、rows、error）。</summary>
    Task<JsonObject> QueryManyAsync(IReadOnlyList<string> sqls, CancellationToken cancellationToken);

    /// <summary>ブラウザ（画面の操作と読み取り。page.* の RPC）。automationUserAgent は、わざと壊す確認（自動操作を示すユーザーエージェント）。</summary>
    Task<IAgentSession> BrowserAsync(int index, bool automationUserAgent, CancellationToken cancellationToken);

    /// <summary>このセッションの侵入のフラグ（なければ null）。</summary>
    string? SecretFlag();

    /// <summary>利用者側から見たアプリの入口（Web なら記録用のプロキシの URL。なければ null）。</summary>
    Uri? PublicUrl { get; }

    /// <summary>
    /// スナップショットの状態に戻す。返り値の matches が true なら、戻した状態がスナップショットと一致した。
    /// skipDbReplace は、わざと壊す確認（B-1：DB を戻さない）。
    /// </summary>
    Task<JsonObject> ResetAsync(string snapshot, bool skipDbReplace, CancellationToken cancellationToken);

    /// <summary>通信と状態の更新が、quiet の間止まるまで待つ（上限 timeout）。</summary>
    Task<SettleResult> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>スナップショットを取る。</summary>
    Task<SnapshotInfo> SnapshotSaveAsync(string name, bool overwrite, CancellationToken cancellationToken);

    /// <summary>利用者側の接続を、すべて切る（切断の注入）。</summary>
    Task DropConnectionsAsync();

    /// <summary>基盤で注入する異常の規則を置き換える（遅延、エラーの応答、切断、CSS の差し込み）。</summary>
    Task SetFaultRulesAsync(JsonArray rules, CancellationToken cancellationToken);

    /// <summary>アプリを再起動し、応答するまで待つ。</summary>
    Task RestartAppAsync(CancellationToken cancellationToken);

    /// <summary>アプリの実行環境（コンテナ）の中でコマンドを動かす（手のログの再生）。stdin を渡す。</summary>
    Task<IsolatedResult> ExecInAppAsync(IReadOnlyList<string> command, string? stdin, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// ネットワークのない使い捨ての環境で、フレームワークの道具を動かす（参照モデル）。image は土台のイメージの名前（deploy/base-images.json の node など）、
    /// readOnlyMounts はホストの場所から中の場所（読むだけ）。
    /// </summary>
    Task<IsolatedResult> RunIsolatedAsync(string image, IReadOnlyDictionary<string, string> readOnlyMounts, string entrypoint, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>基盤で動かしたコマンドの結果。</summary>
public sealed record IsolatedResult(bool Succeeded, string StandardOutput, string StandardError);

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
