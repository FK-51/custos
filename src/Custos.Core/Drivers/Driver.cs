using System.Text.Json.Nodes;
using Custos.Core.Facts;

namespace Custos.Core.Drivers;

/// <summary>
/// ドライバの契約（アダプタ適合キットの作業指示書 第4.3節、設計書 第14.3節・第14.8節）。
/// ドライバは、プロトコルごとの薄い部分：基盤の生の記録から事実を作る、利用者として入力を送る、
/// settle・時計・乱数・リセット・異常をアプリと結ぶ、能力を宣言する。アプリの中で動く部品（テスト用API、SDK）もドライバに属する。
/// ドライバは事実を報告するだけで、所見（Finding）を作らず、判定の型を参照しない（制約3。解析器 CUS010 が検査する）。
/// 入力は直さずに送り、送れないものは「送れない」と返す（制約4）。対応しない能力は宣言しない。
/// 隔離の構成（どのネットワーク、どのマウント）は基盤が決め、ドライバは <see cref="DriverContext"/> で渡されたものだけを使う。
/// </summary>
public interface IDriver : IAsyncDisposable
{
    /// <summary>宣言（名前、版、能力）。</summary>
    DriverDeclaration Declaration { get; }

    /// <summary>
    /// 健康の確認：アプリがプロトコルの上で応答するか（Socket.IO なら握手が通るか）。
    /// 起動と終了は基盤が行う（ドライバが渡すものは <see cref="DriverDeclaration.Deployment"/>）。
    /// </summary>
    Task<DriverHealth> HealthAsync(CancellationToken cancellationToken);

    /// <summary>利用者（役）として接続を開く。</summary>
    Task<OpenResult> OpenAsync(DriverUser user, OpenOptions options, CancellationToken cancellationToken);

    /// <summary>利用者（役）として入力を送る。入力は直さない。送れなければ <see cref="SendStatus.NotSendable"/> と理由を返す。</summary>
    Task<SendResult> SendAsync(DriverUser user, DriverInput input, CancellationToken cancellationToken);

    /// <summary>利用者（役）の接続を閉じる。forget なら、その利用者の覚えている値も捨てる。</summary>
    Task CloseAsync(DriverUser user, bool forget, CancellationToken cancellationToken);

    /// <summary>複数の利用者の入力を、同時に送る（ops.concurrent。二重の処理、時間切れと着手の同時など）。入力は直さない。</summary>
    Task SendConcurrentAsync(IReadOnlyList<(DriverUser User, DriverInput Input)> items, CancellationToken cancellationToken);

    /// <summary>利用者ごとに値を覚えさせる（相手役のボットが部屋の ID などに使う）。</summary>
    Task RememberAsync(DriverUser user, string key, string value, CancellationToken cancellationToken);

    /// <summary>
    /// 相手役のボットを、ドライバの側で回す（ops.bot）。request は、利用者の名前（users）、ボットの約束事（protocol：検証用リポジトリの bot.yaml）、
    /// 方針（policy）、種（seed）、手の上限（max_moves）、時間の上限（timeout_ms）など。返り値は、打った手の数（moves）、止まった理由（stop_reason）、手の記録（trace）。
    /// via は、ボットを回す部品（<see cref="DriverUser.Honest"/> か <see cref="DriverUser.Attacker"/>）。
    /// </summary>
    Task<JsonObject> PlayBotAsync(string via, JsonObject request, CancellationToken cancellationToken);

    /// <summary>
    /// プロトコルの決まりに合わない形の入力（ops.raw）。name と payload（引数の配列）を元に、公式のクライアントでは作れない壊れた枠を並べる
    /// （途中で切れた中身、知らない種類、巨大な番号など）。Mutation は崩し方の名前（所見の場所に使うので、版をまたいで変えない）。
    /// 中身の文字列（{room} などの置き換え前の値）はそのまま枠に入れる。宣言していなければ空。
    /// </summary>
    IReadOnlyList<MalformedInput> MalformedInputs(string name, JsonNode? payload);

    /// <summary>
    /// 事実の列（通し番号が since より後）。呼ばれた時点までの生の記録を、事実にしてから返す。
    /// 生の記録のうち事実にできなかった部分は、必ず <see cref="UnreadableFact"/> として含める。
    /// </summary>
    IReadOnlyList<Fact> Facts(long since);

    /// <summary>
    /// 通信の中の状態を読む（状態スキーマの source.socket のキー）。値を取り出した送受信を出どころにした <see cref="StateFact"/> を、利用者ごとに返す。
    /// fromRawSeq より後の通信だけを見る（0 ならセッションのはじめから）。
    /// </summary>
    IReadOnlyList<StateFact> ReadState(CommunicationStateKey key, long fromRawSeq);

    /// <summary>
    /// 通信の動き：最後に動きのあった時刻（生存確認だけの送受信を除く）と、答えの返っていない要求の数（答えを待つのが普通の要求、
    /// たとえば長いポーリングを除く）。共通コアの完了待ちが、基盤の DB の静けさと合わせて使う。
    /// </summary>
    DriverActivity Activity();

    /// <summary>通信と、アプリの中の非同期の処理が止まるまで待つ（control.settle）。</summary>
    Task<ControlFact> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>
    /// リセットのうち、ドライバが受け持つ部分（control.reset）。phase が before なら、基盤が DB を戻す前（利用者の接続を閉じる、
    /// アプリの中の異常の数を残す）、after なら戻した後（アプリの中のキャッシュを捨てる、切り替えていた異常を戻す）。
    /// </summary>
    Task<ControlFact> ResetAsync(ResetPhase phase, CancellationToken cancellationToken);

    /// <summary>時計を操作する（control.clock）。宣言していなければ例外。</summary>
    Task<ControlFact> ClockAsync(ClockCommand command, CancellationToken cancellationToken);

    /// <summary>
    /// 乱数の種を決める（control.seed）。seed が null なら、本物の乱数に戻す。sample が 1 以上なら、その種で出る乱数の見本を返す
    /// （ControlFact.Data の samples。アプリに渡る乱数の列は変えない）。宣言していなければ例外。
    /// </summary>
    Task<ControlFact> SeedAsync(string? seed, int sample, CancellationToken cancellationToken);

    /// <summary>
    /// アプリの中の部品（あれば）の宣言を読む：部品が応答したか、部品の契約の版、宣言した能力。ControlSeq は管理側の呼び出しの記録の番号
    /// （基盤の記録と突き合わせる）。部品のないドライバは Present を false にする。
    /// </summary>
    Task<DriverPartReport> InAppPartAsync(CancellationToken cancellationToken);

    /// <summary>アプリの中の異常を切り替える（control.faults）。宣言していなければ例外。sticky なら、リセットの後も有効にし直す。</summary>
    Task<ControlFact> FaultAsync(string name, bool enabled, bool sticky, CancellationToken cancellationToken);

    /// <summary>
    /// アプリの中の異常の一覧（control.faults）。Hits は異常の箇所を通った回数（数えていなければ null）。残している異常（sticky）は、
    /// リセットで消えた分を足した累計。宣言していなければ例外。
    /// </summary>
    Task<IReadOnlyList<DriverFault>> FaultsAsync(CancellationToken cancellationToken);

    /// <summary>アプリの中の異常をすべて無効にし、残している異常を忘れる（control.faults）。宣言していなければ例外。</summary>
    Task<ControlFact> ClearFaultsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 基盤の異常の規則（rules.json の形）のうち、プロトコルの言葉で書いたもの（match.event：イベントの名前。* はすべて、match.dir：向き）を、
    /// 基盤のプロキシが読み解かずに当てられる形（match.message_regex：メッセージに当てる正規表現、match.split：本文の中のメッセージの区切り）に直す。
    /// プロトコルの言葉を使っていない規則は、そのまま返す。
    /// </summary>
    JsonArray CompileFaultRules(JsonArray rules);

    /// <summary>
    /// 負荷を出す（ops.load）：LLM を使わないボットの対局を、同時に Concurrency 局ずつ、合わせて Games 局。性能の計測（設計書 第13章、第23章）に使う。
    /// 宣言していなければ例外。
    /// </summary>
    Task<DriverLoadResult> RunLoadAsync(DriverLoad request, CancellationToken cancellationToken);
}

/// <summary>
/// ドライバの宣言。Name は app.yaml の adapter に書く名前（例：web-socketio）。Version はドライバの版、ProtocolVersion は契約の版。
/// Capabilities は能力ごとの名前と版（<see cref="DriverCapabilities"/>）。Deployment は基盤に渡すもの。
/// </summary>
public sealed record DriverDeclaration(
    string Name,
    string Version,
    int ProtocolVersion,
    IReadOnlyList<DriverCapability> Capabilities,
    DriverDeployment Deployment,
    DriverAgentHints? AgentHints = null)
{
    /// <summary>この契約の版。</summary>
    public const int CurrentProtocolVersion = 1;

    /// <summary>能力を宣言しているか。</summary>
    public bool Has(string capability) => Capabilities.Any(c => c.Name == capability);

    /// <summary>能力の版（宣言していなければ null）。</summary>
    public int? VersionOf(string capability) => Capabilities.FirstOrDefault(c => c.Name == capability)?.Version;
}

/// <summary>能力の名前と版（設計書 第14.8節：プロトコル全体と各能力に、別々に版を付ける）。</summary>
public sealed record DriverCapability(string Name, int Version, string? Detail = null);

/// <summary>能力の名前。対応しない能力は宣言しない。</summary>
public static class DriverCapabilities
{
    /// <summary>接続の事実（開いた、閉じた、利用者、アプリが付けた識別子）。</summary>
    public const string FactsConnection = "facts.connection";

    /// <summary>送受信の事実。</summary>
    public const string FactsMessage = "facts.message";

    /// <summary>通信の中の状態の読み取り（<see cref="IDriver.ReadState"/>）。</summary>
    public const string FactsState = "facts.state";

    /// <summary>ログと異常の事実（アプリの出力、終了、再起動）。</summary>
    public const string FactsLog = "facts.log";

    /// <summary>利用者として接続を開く、入力を送る、閉じる。</summary>
    public const string OpsSession = "ops.session";

    /// <summary>プロトコルの決まりに合わない形（壊れた形）の入力を、そのまま送る（<see cref="DriverInput.Raw"/>）。</summary>
    public const string OpsRaw = "ops.raw";

    /// <summary>複数の利用者の入力を、同時に送る。</summary>
    public const string OpsConcurrent = "ops.concurrent";

    /// <summary>相手役のボットを、ドライバの側で回す（応答の速さのため）。</summary>
    public const string OpsBot = "ops.bot";

    /// <summary>負荷をかける（性能の計測。キットの対象にはしない）。</summary>
    public const string OpsLoad = "ops.load";

    /// <summary>完了待ち。</summary>
    public const string ControlSettle = "control.settle";

    /// <summary>リセット（ドライバの受け持つ部分）。</summary>
    public const string ControlReset = "control.reset";

    /// <summary>時計。</summary>
    public const string ControlClock = "control.clock";

    /// <summary>乱数の種。</summary>
    public const string ControlSeed = "control.seed";

    /// <summary>アプリの中の異常の切り替え。</summary>
    public const string ControlFaults = "control.faults";

    /// <summary>知っている能力の名前。</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        FactsConnection, FactsMessage, FactsState, FactsLog,
        OpsSession, OpsRaw, OpsConcurrent, OpsBot, OpsLoad,
        ControlSettle, ControlReset, ControlClock, ControlSeed, ControlFaults,
    ];
}

/// <summary>
/// ドライバが基盤に渡すもの。UserAgentImage は利用者として話す部品（コンテナ）の作り方、InAppPart はテスト用ビルドに入れるアプリの中の部品の置き場所、
/// ProtocolPaths は利用者側の通信のうち、このプロトコルが使う経路（基盤が生の記録に本文を残す範囲の目安）、
/// BlockedPaths は利用者側から使わせない経路（テスト用APIなど。基盤のプロキシが遮断する）、
/// Transports は接続の方式（<see cref="OpenOptions.Transport"/> に渡せる値。適合テストは方式ごとに記録を確かめる）、
/// InAppEndpoints はアプリの中の部品の口（「GET /__verify/capabilities」の形。本番用ビルドで応答しないことを基盤が確かめる）。
/// </summary>
public sealed record DriverDeployment(
    string? UserAgentProject,
    string? UserAgentDockerfile,
    string? InAppPart,
    IReadOnlyList<string> ProtocolPaths,
    IReadOnlyList<string> BlockedPaths,
    IReadOnlyList<string>? Transports = null,
    IReadOnlyList<string>? InAppEndpoints = null);

/// <summary>
/// アプリの中の部品の宣言（<see cref="IDriver.InAppPartAsync"/>）。Status は部品の応答の状態（応答がなければ 0）、ProtocolVersion は部品の契約の版、
/// Declaration は部品が返した宣言の中身。
/// </summary>
public sealed record DriverPartReport(bool Present, int Status, string? ProtocolVersion, JsonNode? Declaration, long? ControlSeq);

/// <summary>
/// AI の役（探索役、攻撃役）の指示に入れる、プロトコルの使い方の断片。ClientUsage はアプリと話すスクリプトの書き方（1文）、
/// ConnectionId はアプリが接続に付ける識別子の呼び名（レポートの users に書かせる値。Socket.IO なら socket.id）。
/// </summary>
public sealed record DriverAgentHints(string ClientUsage, string ConnectionId);

/// <summary>
/// 負荷の指定（<see cref="IDriver.RunLoadAsync"/>）。Transport は接続の方式（null ならドライバの既定）、Headers は利用者の接続に付けるヘッダー、
/// BotProtocol は相手役の約束（rules/bot-protocol.yaml）、Setup は1対局の準備の入力（scenarios/perf/setup.yaml の emit の引数）。
/// </summary>
public sealed record DriverLoad(int Games, int Concurrency, int Seed, string? Transport, IReadOnlyDictionary<string, string>? Headers, JsonObject BotProtocol, JsonArray Setup, TimeSpan GameTimeout);

/// <summary>
/// 負荷の結果。LatencyMs は手を送ってから応答が届くまでの時間、SendLagMs は送る予定の時刻からの遅れ（負荷を出す側が追いついているか）、
/// WallMs は全体の時間（分からなければ null）、CpuMs は負荷を出した側の CPU の時間。
/// </summary>
public sealed record DriverLoadResult(int Completed, int Moves, double ErrorRate, IReadOnlyList<double> LatencyMs, IReadOnlyList<double> SendLagMs, long? WallMs, double CpuMs);

/// <summary>通信の動き（<see cref="IDriver.Activity"/>）。動きがまだなければ LastActivity は <see cref="DateTimeOffset.MinValue"/>。</summary>
public sealed record DriverActivity(DateTimeOffset LastActivity, int OpenRequests);

/// <summary>アプリの中の異常（<see cref="IDriver.FaultsAsync"/>）。Loaded は、定義を読み込めたか。</summary>
public sealed record DriverFault(string Name, bool Enabled, bool Loaded, int? Hits);

/// <summary>利用者（役）。Name は利用者の名前（シナリオの user）、Via はどの部品から話すか（honest：正直な利用者、attacker：攻撃者）。</summary>
public sealed record DriverUser(string Name, string Via = DriverUser.Honest)
{
    /// <summary>正直な利用者。</summary>
    public const string Honest = "honest";

    /// <summary>攻撃者。</summary>
    public const string Attacker = "attacker";
}

/// <summary>
/// 接続を開くときの指定。Transport は通信の方式（ドライバが宣言したもの）、Headers と Query は接続の要求に付けるもの。
/// Url は入口を変えるとき（省くと利用者側から見たアプリの入口）。Raw なら、壊れた形の入力を送るための生の接続を開く（ops.raw）。
/// Extra はドライバごとの指定（ドライバの文書に書く）。
/// </summary>
public sealed record OpenOptions(
    string? Transport = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    IReadOnlyDictionary<string, string>? Query = null,
    TimeSpan? Timeout = null,
    Uri? Url = null,
    bool Raw = false,
    IReadOnlyDictionary<string, string>? Extra = null);

/// <summary>接続を開いた結果。Connection はドライバの接続の識別子、AppId はアプリが付けた識別子。</summary>
public sealed record OpenResult(bool Connected, string? Connection, string? AppId, string? Detail);

/// <summary>
/// 送る入力。Channel は Event か Request（返事を待つなら Request）。Name は名前、Payload は中身（Socket.IO なら引数の配列）。
/// Raw を指定したときは、Name と Payload を使わず、そのバイト列をプロトコルの枠に入れてそのまま送る（ops.raw）。
/// Remember は、返事の中の値（JSONPath）を利用者ごとに覚えるときの、名前から JSONPath。
/// </summary>
public sealed record DriverInput(
    MessageChannel Channel,
    string? Name,
    JsonNode? Payload,
    DriverRawInput? Raw = null,
    IReadOnlyDictionary<string, string>? Remember = null,
    TimeSpan? Timeout = null);

/// <summary>壊れた形の入力。Text か Base64 のどちらか。</summary>
public sealed record DriverRawInput(string? Text, string? Base64);

/// <summary>プロトコルの決まりに合わない形の入力と、その崩し方の名前。</summary>
public sealed record MalformedInput(string Mutation, DriverRawInput Raw);

/// <summary>送った結果。</summary>
public enum SendStatus
{
    /// <summary>送った。</summary>
    Sent,

    /// <summary>この形は送れない（直して送ることはしない）。</summary>
    NotSendable,

    /// <summary>送ろうとして失敗した（接続がない、時間切れなど）。</summary>
    Failed,
}

/// <summary>送った結果。Reply は返事（Request のとき）。Reason は送れなかった理由。</summary>
public sealed record SendResult(SendStatus Status, string? Reason, JsonNode? Reply);

/// <summary>健康の確認の結果。Responded はアプリが答えたか（答えなければ、止まっているか落ちている）、Healthy はプロトコルの上で正しく答えたか。</summary>
public sealed record DriverHealth(bool Healthy, bool Responded, string Detail);

/// <summary>リセットのどの段階か。</summary>
public enum ResetPhase
{
    /// <summary>基盤が状態を戻す前。</summary>
    Before,

    /// <summary>基盤が状態を戻した後。</summary>
    After,
}

/// <summary>時計の操作。Action は freeze、resume、advance、set。Milliseconds は advance の量、EpochMs は set の時刻。</summary>
public sealed record ClockCommand(string Action, long? Milliseconds = null, long? EpochMs = null);

/// <summary>
/// 通信の中の状態のキー（状態スキーマの source.socket）。Events のどれかの、中身の最初の要素に JSONPath（Path）を当てて取り出す。
/// </summary>
public sealed record CommunicationStateKey(string Key, IReadOnlyList<string> Events, string Path);
