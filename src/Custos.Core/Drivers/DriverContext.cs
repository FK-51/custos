using System.Text.Json.Nodes;

namespace Custos.Core.Drivers;

/// <summary>
/// ドライバに渡すもの（基盤が作る）。ドライバはこれだけを使う：生の記録を読む口、利用者として話す部品を呼ぶ口、
/// 管理側からアプリの制御の口（テスト用API）を呼ぶ口、書いてよい場所、設定。Docker、検証設定、結果の保存先、判定器は渡さない。
/// </summary>
public sealed record DriverContext(
    IRawRecords Raw,
    IUserAgents UserAgents,
    IManagementChannel Management,
    string StateDirectory,
    DriverSettings Settings,
    Action<string> Log);

/// <summary>
/// ドライバの設定（検証用リポジトリの environment.yaml のうち、ドライバに渡す値）。
/// PublicUrl は利用者側から見たアプリの入口（記録用のプロキシ）、ProtocolPath はプロトコルの経路（Socket.IO なら /socket.io/）、
/// ServerPort はアプリが待ち受けるポート、TestApi はアプリの中の部品（テスト用API）があるか、Extra はドライバごとの値。
/// </summary>
public sealed record DriverSettings(
    Uri PublicUrl,
    string ProtocolPath,
    int ServerPort,
    bool TestApi,
    IReadOnlyDictionary<string, string> Extra);

/// <summary>
/// 基盤の生の記録の1単位（流れ、通し番号、時刻、中身）。中身の形はプラットフォーム群ごとに決まる（Web 群は WebRawRecord）。
/// </summary>
public sealed record RawRecord(string Stream, long Seq, DateTimeOffset At, JsonObject Data);

/// <summary>基盤の生の記録を読む口（読むだけ）。</summary>
public interface IRawRecords
{
    /// <summary>流れの最後の通し番号（まだなければ 0）。</summary>
    long LastSeq(string stream);

    /// <summary>流れの、通し番号が since より後の記録（書きかけの最後の単位は含めない）。</summary>
    IReadOnlyList<RawRecord> Read(string stream, long since);
}

/// <summary>
/// 利用者として話す部品（ドライバのコンテナの部品）を呼ぶ口。via はどの部品か（<see cref="DriverUser.Honest"/>、<see cref="DriverUser.Attacker"/>）。
/// 部品は、利用者側のネットワークにだけつながる。
/// </summary>
public interface IUserAgents
{
    /// <summary>部品のメソッドを呼ぶ。</summary>
    Task<JsonNode?> CallAsync(string via, string method, JsonObject parameters, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// 管理側からアプリを呼ぶ口。基盤が呼び出しを生の記録の control の流れに残す。
/// port が Control なら制御の口（テスト用API のポート）、App ならアプリのポート（健康の確認の握手など）。
/// 応答は status と body（JSON。読めなければ text）。
/// </summary>
public interface IManagementChannel
{
    /// <summary>呼ぶ。</summary>
    Task<ManagementResponse> RequestAsync(ManagementPort port, string method, string path, JsonObject? body, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>管理側から呼ぶアプリのポート。</summary>
public enum ManagementPort
{
    /// <summary>制御の口（テスト用API。テスト用ビルドだけにある）。</summary>
    Control,

    /// <summary>アプリが利用者に向けて待ち受けるポート（管理側のネットワークから直接）。</summary>
    App,
}

/// <summary>管理側からの呼び出しの応答。Seq は control の流れに残した通し番号。</summary>
public sealed record ManagementResponse(int Status, JsonNode? Body, string? Text, long Seq);
