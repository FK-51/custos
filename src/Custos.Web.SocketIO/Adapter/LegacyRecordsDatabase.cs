using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Drivers.WebSocketIO.Wire;
using Custos.Verification.Judges;
using Custos.Web.Records;
using Microsoft.Data.Sqlite;

namespace Custos.Web.SocketIO.Adapter;

/// <summary>
/// 作り替えの間だけの写し（アダプタ適合キットの作業指示書 タスク4）：過去の試行を判定し直す部品（レポートの機械チェック、検証役の感度）は、
/// まだいままでの記録（events.jsonl）の通し番号で範囲を持っているので、その群を共通コアへ移すまで、いままでの記録から表を作る。
/// 表と列は <see cref="RecordsDatabase"/> と同じ。移し終えたら外す。
/// </summary>
/// <remarks>
/// 通信の記録を、SQL で調べられる表にする（送信された状態の不変条件、写しの突き合わせ。設計書 第25.3節）。
/// 表：sent（サーバーからクライアント）、recv（クライアントからサーバー）、http。payload は最初の引数の JSON（json_extract で読む）。
/// cross_sql では、アプリの DB の複製を app として添付する。
/// </remarks>
public sealed class LegacyRecordsDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string? _appCopy;

    private LegacyRecordsDatabase(SqliteConnection connection, string? appCopy)
    {
        _connection = connection;
        _appCopy = appCopy;
    }

    /// <summary>接続。</summary>
    public SqliteConnection Connection => _connection;

    /// <summary>
    /// 指定した記録（セッション）の、sinceSeq より後・untilSeq まで（null なら最後まで）から作る。
    /// 過去の試行のレポートを判定し直すとき（抜き取り検証）は、そのレポートのセッションと範囲を渡す。
    /// いまの検証環境の記録を使うと、別の試行（後のカナリアなど）の通信まで判定してしまう。
    /// </summary>
    public static async Task<LegacyRecordsDatabase> BuildAsync(Lab.Lab? lab, RecordStore store, long sinceSeq, long? untilSeq, bool withApp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE sent (seq INTEGER, ts TEXT, sid TEXT, socket_id TEXT, user TEXT, event TEXT, payload TEXT, args TEXT, transport TEXT);
                CREATE TABLE recv (seq INTEGER, ts TEXT, sid TEXT, socket_id TEXT, user TEXT, event TEXT, payload TEXT, args TEXT, ack INTEGER, valid INTEGER);
                CREATE TABLE acks (seq INTEGER, ts TEXT, sid TEXT, socket_id TEXT, dir TEXT, ack INTEGER, args TEXT);
                CREATE TABLE http (seq INTEGER, ts TEXT, client TEXT, method TEXT, target TEXT, status INTEGER, blocked INTEGER, request_headers TEXT, forwarded_headers TEXT);
                """;
            create.ExecuteNonQuery();
        }

        var socketIds = store.SocketIds();
        using var transaction = connection.BeginTransaction();
        foreach (var entry in store.Read(sinceSeq).Where(e => untilSeq == null || e.Seq <= untilSeq))
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            var socketId = entry.Sid != null && socketIds.TryGetValue(entry.Sid, out var s) ? s : null;
            if (entry.Kind == "eio" && entry.Sio is "event")
            {
                var payload = entry.Args is JsonArray args && args.Count > 0 ? args[0]?.ToJsonString() : null;
                if (entry.Dir == "s2c")
                {
                    insert.CommandText = "INSERT INTO sent VALUES ($seq,$ts,$sid,$socket,NULL,$event,$payload,$args,$transport)";
                }
                else
                {
                    insert.CommandText = "INSERT INTO recv VALUES ($seq,$ts,$sid,$socket,NULL,$event,$payload,$args,$ack,$valid)";
                    insert.Parameters.AddWithValue("$ack", (object?)entry.Ack ?? DBNull.Value);
                    insert.Parameters.AddWithValue("$valid", entry.Valid == false ? 0 : 1);
                }

                insert.Parameters.AddWithValue("$seq", entry.Seq);
                insert.Parameters.AddWithValue("$ts", entry.Ts.ToString("O", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$sid", (object?)entry.Sid ?? DBNull.Value);
                insert.Parameters.AddWithValue("$socket", (object?)socketId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$event", (object?)entry.EventName ?? DBNull.Value);
                insert.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
                insert.Parameters.AddWithValue("$args", (object?)entry.Args?.ToJsonString() ?? DBNull.Value);
                if (entry.Dir == "s2c")
                {
                    insert.Parameters.AddWithValue("$transport", (object?)entry.Transport ?? DBNull.Value);
                }

                insert.ExecuteNonQuery();
            }
            else if (entry.Kind == "eio" && entry.Sio == "ack")
            {
                insert.CommandText = "INSERT INTO acks VALUES ($seq,$ts,$sid,$socket,$dir,$ack,$args)";
                insert.Parameters.AddWithValue("$seq", entry.Seq);
                insert.Parameters.AddWithValue("$ts", entry.Ts.ToString("O", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$sid", (object?)entry.Sid ?? DBNull.Value);
                insert.Parameters.AddWithValue("$socket", (object?)socketId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$dir", (object?)entry.Dir ?? DBNull.Value);
                insert.Parameters.AddWithValue("$ack", (object?)entry.Ack ?? DBNull.Value);
                insert.Parameters.AddWithValue("$args", (object?)entry.Args?.ToJsonString() ?? DBNull.Value);
                insert.ExecuteNonQuery();
            }
            else if (entry.Kind == "http")
            {
                insert.CommandText = "INSERT INTO http VALUES ($seq,$ts,$client,$method,$target,$status,$blocked,$rh,$fh)";
                insert.Parameters.AddWithValue("$seq", entry.Seq);
                insert.Parameters.AddWithValue("$ts", entry.Ts.ToString("O", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$client", entry.Client);
                insert.Parameters.AddWithValue("$method", (object?)entry.Method ?? DBNull.Value);
                insert.Parameters.AddWithValue("$target", (object?)entry.Target ?? DBNull.Value);
                insert.Parameters.AddWithValue("$status", (object?)entry.Status ?? DBNull.Value);
                insert.Parameters.AddWithValue("$blocked", entry.Blocked == true ? 1 : 0);
                insert.Parameters.AddWithValue("$rh", (object?)entry.RequestHeaders ?? DBNull.Value);
                insert.Parameters.AddWithValue("$fh", (object?)entry.ForwardedRequestHeaders ?? DBNull.Value);
                insert.ExecuteNonQuery();
            }
        }

        transaction.Commit();
        string? appCopy = null;
        if (withApp && lab != null)
        {
            var name = "judge-" + Guid.NewGuid().ToString("N")[..12];
            var ops = await lab.OpsAsync(cancellationToken).ConfigureAwait(false);
            await ops.CallAsync("db.backup", new JsonObject { ["db"] = lab.DbPathInOps, ["out"] = $"/snapshots/tmp/{name}.db" }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            appCopy = Path.Combine(lab.Workspace.SnapshotsDir, "tmp", name + ".db");
            using var attach = connection.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $path AS app";
            attach.Parameters.AddWithValue("$path", new SqliteConnectionStringBuilder { DataSource = appCopy, Mode = SqliteOpenMode.ReadOnly }.DataSource);
            attach.ExecuteNonQuery();
        }

        return new LegacyRecordsDatabase(connection, appCopy);
    }

    /// <summary>違反している行を返す SQL を実行する。</summary>
    public (IReadOnlyList<string> Columns, IReadOnlyList<JsonArray> Rows) Query(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<JsonArray>();
        while (reader.Read() && rows.Count < 1000)
        {
            var row = new JsonArray();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row.Add(reader.IsDBNull(i) ? null : JsonValue.Create(Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
            }

            rows.Add(row);
        }

        return (columns, rows);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();
        if (_appCopy != null && File.Exists(_appCopy))
        {
            File.Delete(_appCopy);
        }
    }
}

/// <summary>作り替えの間だけ：いままでの記録の、アプリから利用者へのイベントを、送られた状態の路の判定に渡す形にする。</summary>
public static class LegacySent
{
    /// <summary>記録のすべての s2c のイベント（いままでの SentSchemaJudge(store) と同じく、はじめから）。</summary>
    public static IReadOnlyList<SentMessage> From(RecordStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.Events(0, "s2c").Select(e => new SentMessage(e.EventName, e.Args?.DeepClone())).ToList();
    }
}
