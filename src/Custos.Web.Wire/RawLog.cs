using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Custos.Web.Wire;

/// <summary>
/// Web 群の基盤の生の記録の種類（raw.jsonl の type）。記録用のプロキシが、プロトコルを解釈せずに残す単位
/// （アダプタ適合キットの作業指示書 タスク3の2）。プロトコル（Socket.IO など）の解釈はドライバが行う。
/// </summary>
public static class RawRecordTypes
{
    /// <summary>利用者側からの TCP の接続を受け付けた。</summary>
    public const string ConnOpen = "conn_open";

    /// <summary>TCP の接続が閉じた（reason に理由）。</summary>
    public const string ConnClose = "conn_close";

    /// <summary>HTTP の要求（頭と、本文を読み終えた後）。</summary>
    public const string HttpRequest = "http_request";

    /// <summary>HTTP の応答（頭と、本文を送り終えた後。request_seq で要求と対応づける）。</summary>
    public const string HttpResponse = "http_response";

    /// <summary>WebSocket のメッセージ（断片を組み立てた後、または制御フレーム）。</summary>
    public const string WsMessage = "ws_message";

    /// <summary>基盤が起こした出来事（遮断、異常の注入、すべての接続を切る）。</summary>
    public const string Note = "note";
}

/// <summary>
/// 生の記録の1単位（raw.jsonl の1行）。通し番号は記録用のプロキシが振り、プロキシを起動し直しても続く。
/// 本文は、ドライバが宣言したプロトコルの経路だけ base64 で残し（BodyKept）、ほかの経路は大きさとハッシュだけにする。
/// </summary>
public sealed class WebRawRecord
{
    /// <summary>通し番号。</summary>
    public long Seq { get; set; }

    /// <summary>時刻（UTC。プロキシのコンテナの時計）。</summary>
    public DateTimeOffset Ts { get; set; }

    /// <summary>種類（<see cref="RawRecordTypes"/>）。</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>接続の番号（プロキシが振る）。</summary>
    public long Conn { get; set; }

    /// <summary>送信元のアドレス。</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>向き：c2s か s2c（WebSocket のメッセージ、注入）。</summary>
    public string? Dir { get; set; }

    /// <summary>HTTP のメソッド。</summary>
    public string? Method { get; set; }

    /// <summary>HTTP の要求の対象（受け取ったまま）。</summary>
    public string? Target { get; set; }

    /// <summary>HTTP の状態。</summary>
    public int? Status { get; set; }

    /// <summary>受け取ったヘッダーの塊（要求なら受け取ったもの、応答ならアプリから受け取ったもの）。</summary>
    public string? Headers { get; set; }

    /// <summary>アプリへ転送した要求のヘッダーの塊（受け取ったものと同じでなければならない。E-4）。</summary>
    public string? ForwardedHeaders { get; set; }

    /// <summary>本文（base64。BodyKept のときだけ）。</summary>
    public string? BodyB64 { get; set; }

    /// <summary>本文の大きさ（転送の枠を外した後）。</summary>
    public long? BodySize { get; set; }

    /// <summary>本文の SHA-256（応答。16進の小文字）。</summary>
    public string? BodySha256 { get; set; }

    /// <summary>本文を残したか（プロトコルの経路か）。</summary>
    public bool? BodyKept { get; set; }

    /// <summary>応答が対応する要求の通し番号。</summary>
    public long? RequestSeq { get; set; }

    /// <summary>要求から応答の終わりまでの時間。</summary>
    public double? DurationMs { get; set; }

    /// <summary>WebSocket のフレームの種類（text、binary、close、ping、pong）。</summary>
    public string? Opcode { get; set; }

    /// <summary>permessage-deflate で圧縮されたメッセージか。</summary>
    public bool? Compressed { get; set; }

    /// <summary>出来事の名前（note）：blocked、injected、drop、drop_all。</summary>
    public string? Event { get; set; }

    /// <summary>注入した異常の規則の名前。</summary>
    public string? Injected { get; set; }

    /// <summary>遮断したか。</summary>
    public bool? Blocked { get; set; }

    /// <summary>閉じた理由、補足。</summary>
    public string? Reason { get; set; }

    /// <summary>本文のバイト列（BodyKept でなければ空）。</summary>
    public byte[] Body() => BodyB64 == null ? [] : Convert.FromBase64String(BodyB64);
}

/// <summary>生の記録の JSON の書き方（1行1件、snake_case、null は書かない）。</summary>
public static class WebRawJson
{
    /// <summary>設定。</summary>
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>1行にする。</summary>
    public static string Serialize(WebRawRecord record) => JsonSerializer.Serialize(record, Options);

    /// <summary>1行を読む。</summary>
    public static WebRawRecord? Deserialize(string line) => JsonSerializer.Deserialize<WebRawRecord>(line, Options);

    /// <summary>JSON のオブジェクトから読む（基盤がドライバに渡す RawRecord.Data）。</summary>
    public static WebRawRecord? FromNode(JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Deserialize<WebRawRecord>(Options);
    }

    /// <summary>JSON のオブジェクトにする。</summary>
    public static JsonObject ToNode(WebRawRecord record) =>
        JsonSerializer.SerializeToNode(record, Options) as JsonObject ?? throw new InvalidOperationException("生の記録を JSON にできません");
}

/// <summary>
/// 生の記録（raw.jsonl）に追記する。通し番号は、既にある行の数から続ける。書き込みは呼び出し側の鍵の中で行う
/// （events.jsonl と同じ順に並べるため）。
/// </summary>
public sealed class RawLogWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private long _seq;

    /// <summary>ファイルを指定して作る。</summary>
    public RawLogWriter(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        if (File.Exists(path))
        {
            _seq = File.ReadLines(path).Count();
        }

        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
    }

    /// <summary>最後の通し番号。</summary>
    public long LastSeq => _seq;

    /// <summary>1件を書く。通し番号と（なければ）時刻を付ける。</summary>
    public long Append(WebRawRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        record.Seq = ++_seq;
        if (record.Ts == default)
        {
            record.Ts = DateTimeOffset.UtcNow;
        }

        _writer.WriteLine(WebRawJson.Serialize(record));
        return record.Seq;
    }

    /// <inheritdoc />
    public void Dispose() => _writer.Dispose();
}

/// <summary>生の記録（raw.jsonl）を読む。書きかけの最後の行は読まない。</summary>
public static class RawLogReader
{
    /// <summary>最後の通し番号（ファイルの終わりの近くだけを読む。なければ 0）。</summary>
    public static long LastSeq(string path)
    {
        if (!File.Exists(path))
        {
            return 0;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;
        for (var window = 64 * 1024L; ; window *= 4)
        {
            var start = Math.Max(0, length - window);
            stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[length - start];
            stream.ReadExactly(buffer);
            var text = Encoding.UTF8.GetString(buffer);

            // 最後の改行より前の、完全な行のうち最後のもの（窓の先頭の行は、窓がファイルの先頭から始まるときだけ完全）
            var end = text.LastIndexOf('\n');
            var lines = end < 0 ? [] : text[..end].Split('\n');
            var first = start == 0 ? 0 : 1;
            for (var i = lines.Length - 1; i >= first; i--)
            {
                if (lines[i].Length == 0)
                {
                    continue;
                }

                try
                {
                    return WebRawJson.Deserialize(lines[i])?.Seq ?? 0;
                }
                catch (JsonException)
                {
                    continue;
                }
            }

            if (start == 0)
            {
                return 0;
            }
        }
    }

    /// <summary>通し番号が since より後の記録。</summary>
    public static IReadOnlyList<WebRawRecord> Read(string path, long since)
    {
        var records = new List<WebRawRecord>();
        if (!File.Exists(path))
        {
            return records;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        var end = text.LastIndexOf('\n');
        if (end < 0)
        {
            return records;
        }

        foreach (var line in text[..end].Split('\n'))
        {
            if (line.Length == 0)
            {
                continue;
            }

            WebRawRecord? record;
            try
            {
                record = WebRawJson.Deserialize(line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (record != null && record.Seq > since)
            {
                records.Add(record);
            }
        }

        return records;
    }
}
