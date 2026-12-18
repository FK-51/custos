using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Custos.Core.Facts;

/// <summary>
/// 事実の種類（アダプタ適合キットの作業指示書 第4.2節）。ドライバが共通コアへ報告するものは、この六つに揃える。
/// 判定器、検査、AI の役、校正、性能は、プロトコルの形（Socket.IO のパケットなど）ではなく、事実だけを読む。
/// </summary>
public enum FactKind
{
    /// <summary>接続：開いた、閉じた。どの利用者（役）の接続か。</summary>
    Connection,

    /// <summary>送受信：時刻、向き、利用者、通信路の種類、名前、中身、対応づけ。</summary>
    Message,

    /// <summary>状態の観測：キー、値、出どころ、観測の時点（ドライバが読むのは通信の中の状態だけ）。</summary>
    State,

    /// <summary>ログと異常：アプリの出力、アプリの終了とその理由。</summary>
    Log,

    /// <summary>制御の結果：settle、スナップショットとリセット、時計、乱数の種、異常の切り替え。</summary>
    Control,

    /// <summary>読めなかったもの：生の記録のうち、事実にできなかった部分（範囲、理由）。黙って捨てることは許さない。</summary>
    Unreadable,
}

/// <summary>
/// 基盤の生の記録の流れの名前。事実の出どころ（<see cref="FactOrigin"/>）は、どの流れの何番かで表す。
/// </summary>
public static class RawStreams
{
    /// <summary>利用者側の通信（Web は記録用のプロキシのバイト列、HTTP、WebSocket の枠。ゲームは受け口のメッセージ）。</summary>
    public const string Traffic = "traffic";

    /// <summary>ドライバがアプリへ送った制御（テスト用 API の呼び出しなど。管理側の経路）。</summary>
    public const string Control = "control";

    /// <summary>アプリの出力と、プロセスやコンテナの終了・再起動。</summary>
    public const string AppOutput = "app_output";

    /// <summary>知っている流れ。</summary>
    public static IReadOnlyList<string> All { get; } = [Traffic, Control, AppOutput];
}

/// <summary>
/// 事実の出どころ（作業指示書 制約5）：基盤の生の記録の流れ（<see cref="RawStreams"/>）と、その通し番号の範囲。
/// 事実と生の記録を突き合わせられるようにするため、すべての事実に付ける。
/// </summary>
public sealed record FactOrigin
{
    /// <summary>作る。範囲が逆なら例外。</summary>
    public FactOrigin(string stream, long first, long last)
    {
        ArgumentException.ThrowIfNullOrEmpty(stream);
        if (first < 1 || last < first)
        {
            throw new ArgumentOutOfRangeException(nameof(last), $"出どころの範囲が正しくありません：{first}〜{last}");
        }

        Stream = stream;
        First = first;
        Last = last;
    }

    /// <summary>生の記録の流れ。</summary>
    public string Stream { get; }

    /// <summary>範囲の最初の通し番号。</summary>
    public long First { get; }

    /// <summary>範囲の最後の通し番号（1件なら First と同じ）。</summary>
    public long Last { get; }

    /// <summary>1件の出どころ。</summary>
    public static FactOrigin At(string stream, long seq) => new(stream, seq, seq);

    /// <summary>その通し番号を含むか。</summary>
    public bool Covers(string stream, long seq) => Stream == stream && First <= seq && seq <= Last;

    /// <inheritdoc />
    public override string ToString() => First == Last ? $"{Stream}#{First}" : $"{Stream}#{First}-{Last}";
}

/// <summary>
/// 事実（作業指示書 第4.2節）。ドライバが、基盤の生の記録から作って報告する。
/// Seq はドライバが振る通し番号（セッションごとに1から、欠けなく増える）。At は観測の時点（生の記録の時刻）。
/// Tick はゲームのティック番号（Web は null）。Origin は出どころ（制約5）。
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ConnectionFact), "connection")]
[JsonDerivedType(typeof(MessageFact), "message")]
[JsonDerivedType(typeof(StateFact), "state")]
[JsonDerivedType(typeof(LogFact), "log")]
[JsonDerivedType(typeof(ControlFact), "control")]
[JsonDerivedType(typeof(UnreadableFact), "unreadable")]
public abstract record Fact
{
    /// <summary>事実の通し番号。</summary>
    public required long Seq { get; init; }

    /// <summary>観測の時点（UTC）。</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>ゲームのティック番号（Web では null）。</summary>
    public long? Tick { get; init; }

    /// <summary>出どころ。</summary>
    public required FactOrigin Origin { get; init; }

    /// <summary>種類（JSON では kind に書く）。</summary>
    [JsonIgnore]
    public FactKind Kind => this switch
    {
        ConnectionFact => FactKind.Connection,
        MessageFact => FactKind.Message,
        StateFact => FactKind.State,
        LogFact => FactKind.Log,
        ControlFact => FactKind.Control,
        UnreadableFact => FactKind.Unreadable,
        _ => throw new InvalidOperationException("知らない種類の事実です：" + GetType().Name),
    };
}

/// <summary>接続の出来事。</summary>
public enum ConnectionEvent
{
    /// <summary>開いた。</summary>
    Opened,

    /// <summary>閉じた。</summary>
    Closed,
}

/// <summary>
/// 接続の事実。Connection はドライバの中で一意な接続の識別子（Socket.IO なら Engine.IO のセッション）。
/// User はどの利用者（役）の接続か（ドライバが開いたものでなければ null）。AppId はアプリがその接続に付けた識別子
/// （Socket.IO の socket.id、ゲームのプレイヤーの ID）。DB の値と突き合わせるときに使う。
/// </summary>
public sealed record ConnectionFact : Fact
{
    /// <summary>接続の識別子。</summary>
    public required string Connection { get; init; }

    /// <summary>出来事。</summary>
    public required ConnectionEvent Event { get; init; }

    /// <summary>利用者（役）。分からなければ null。</summary>
    public string? User { get; init; }

    /// <summary>アプリが付けた識別子。分からなければ null。</summary>
    public string? AppId { get; init; }

    /// <summary>通信の方式（polling、websocket、http、grpc など）。</summary>
    public string? Transport { get; init; }

    /// <summary>閉じた理由（分かれば）。</summary>
    public string? Reason { get; init; }

}

/// <summary>送受信の向き。</summary>
public enum MessageDirection
{
    /// <summary>利用者からアプリへ。</summary>
    ToApp,

    /// <summary>アプリから利用者へ。</summary>
    FromApp,
}

/// <summary>通信路の種類。</summary>
public enum MessageChannel
{
    /// <summary>返事を求めない、名前の付いた知らせ（Socket.IO のイベント、ゲームの通知）。</summary>
    Event,

    /// <summary>対応する返事を求める送信（HTTP の要求、確認応答を求める Socket.IO のイベント、ゲームの命令）。</summary>
    Request,

    /// <summary>要求への返事（HTTP の応答、Socket.IO の確認応答、命令の結果）。Correlation で要求と対応づける。</summary>
    Response,

    /// <summary>名前のない枠（生存確認、制御の枠、ティックごとの状態）。</summary>
    Frame,
}

/// <summary>
/// 送受信の事実。User は送り手（ToApp）か受け手（FromApp）の利用者。
/// Payload は正規化した JSON（<see cref="FactJson"/>）。大きすぎるときは null にし、PayloadSize と PayloadSha256 だけを持つ。
/// Correlation は対応づけ（確認応答の番号、要求と応答の番号）。Valid が false なら、プロトコルの決まりに合わない形だった（Error に理由）。
/// Meta はプロトコルに固有の補足（名前空間、トランスポートなど）で、判定器は読まない。
/// </summary>
public sealed record MessageFact : Fact
{
    /// <summary>向き。</summary>
    public required MessageDirection Direction { get; init; }

    /// <summary>接続の識別子。</summary>
    public required string Connection { get; init; }

    /// <summary>送り手か受け手の利用者。分からなければ null。</summary>
    public string? User { get; init; }

    /// <summary>通信路の種類。</summary>
    public required MessageChannel Channel { get; init; }

    /// <summary>名前（イベント名、メソッドと経路の型、命令の名前）。返事は要求と同じ名前か null。</summary>
    public string? Name { get; init; }

    /// <summary>正規化した中身。大きすぎれば null。</summary>
    public JsonNode? Payload { get; init; }

    /// <summary>正規化した中身の UTF-8 のバイト数。</summary>
    public required long PayloadSize { get; init; }

    /// <summary>正規化した中身の SHA-256（16進の小文字）。</summary>
    public required string PayloadSha256 { get; init; }

    /// <summary>対応づけ（確認応答の番号、要求と応答の番号）。なければ null。</summary>
    public string? Correlation { get; init; }

    /// <summary>プロトコルの決まりに合う形か。</summary>
    public bool Valid { get; init; } = true;

    /// <summary>決まりに合わない理由。</summary>
    public string? Error { get; init; }

    /// <summary>中身にバイナリ（添付）を含むか。</summary>
    public bool Binary { get; init; }

    /// <summary>生存確認や、通信路を保つための枠か（完了待ちの「動き」に数えない読み手がある）。</summary>
    public bool Keepalive { get; init; }

    /// <summary>通信の方式（polling、websocket、http、grpc など。分からなければ null）。</summary>
    public string? Transport { get; init; }

    /// <summary>プロトコルに固有の補足（判定器は読まない）。</summary>
    public IReadOnlyDictionary<string, string>? Meta { get; init; }

}

/// <summary>
/// 状態の観測の事実。ドライバが読むのは通信の中の状態だけ（DB と画面は基盤が読む）。
/// Entity は誰の値か（利用者ごとのキーなら、その利用者の接続の AppId）。Source は出どころ（message：通信の中、sdk：エンジンの報告）。
/// Origin は値を取り出した送受信の出どころ。
/// </summary>
public sealed record StateFact : Fact
{
    /// <summary>状態スキーマのキー。</summary>
    public required string Key { get; init; }

    /// <summary>誰の値か。</summary>
    public string? Entity { get; init; }

    /// <summary>利用者。</summary>
    public string? User { get; init; }

    /// <summary>値。</summary>
    public JsonNode? Value { get; init; }

    /// <summary>出どころ。</summary>
    public required string Source { get; init; }

}

/// <summary>ログと異常の出来事。</summary>
public enum LogEvent
{
    /// <summary>アプリの出力の1行。</summary>
    Output,

    /// <summary>アプリが終わった。</summary>
    Exit,

    /// <summary>アプリが再起動した。</summary>
    Restart,
}

/// <summary>ログと異常の事実。Exit なら ExitCode と Reason（crash、oom、killed、stopped など）を持つ。</summary>
public sealed record LogFact : Fact
{
    /// <summary>出来事。</summary>
    public required LogEvent Event { get; init; }

    /// <summary>出力の流れ（stdout、stderr）。</summary>
    public string? Stream { get; init; }

    /// <summary>出力の行。</summary>
    public string? Text { get; init; }

    /// <summary>終了コード。</summary>
    public int? ExitCode { get; init; }

    /// <summary>終了や再起動の理由。</summary>
    public string? Reason { get; init; }

}

/// <summary>制御の種類。</summary>
public enum ControlAction
{
    /// <summary>通信と状態の更新が止まるまで待った。</summary>
    Settle,

    /// <summary>スナップショットを取った。</summary>
    Snapshot,

    /// <summary>スナップショットに戻した。</summary>
    Reset,

    /// <summary>時計を止めた、進めた、戻した。</summary>
    Clock,

    /// <summary>乱数の種を決めた。</summary>
    Seed,

    /// <summary>異常を切り替えた。</summary>
    Fault,
}

/// <summary>
/// 制御の結果の事実。StateMatched はリセットで、戻した状態のハッシュがスナップショットと一致したか。
/// Data は制御ごとの値（時計の時刻、乱数の種、異常の名前など）。
/// </summary>
public sealed record ControlFact : Fact
{
    /// <summary>制御の種類。</summary>
    public required ControlAction Action { get; init; }

    /// <summary>成功したか。</summary>
    public required bool Ok { get; init; }

    /// <summary>説明。</summary>
    public string? Detail { get; init; }

    /// <summary>リセット：状態のハッシュが一致したか。</summary>
    public bool? StateMatched { get; init; }

    /// <summary>状態のハッシュ。</summary>
    public string? StateHash { get; init; }

    /// <summary>制御ごとの値。</summary>
    public JsonNode? Data { get; init; }

}

/// <summary>
/// 読めなかったものの事実。生の記録のうち、事実にできなかった部分の範囲（Origin）と理由。
/// Excerpt は先頭の一部（読める文字か base64）。
/// </summary>
public sealed record UnreadableFact : Fact
{
    /// <summary>理由。</summary>
    public required string Reason { get; init; }

    /// <summary>向き（分かれば）。</summary>
    public MessageDirection? Direction { get; init; }

    /// <summary>接続の識別子（分かれば）。</summary>
    public string? Connection { get; init; }

    /// <summary>読めなかった部分のバイト数。</summary>
    public long Bytes { get; init; }

    /// <summary>先頭の一部。</summary>
    public string? Excerpt { get; init; }

}
