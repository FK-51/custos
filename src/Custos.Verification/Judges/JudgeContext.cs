using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Conformance;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Judging;
using Custos.Core.Results;
using Microsoft.Data.Sqlite;

namespace Custos.Verification.Judges;

/// <summary>
/// 判定の起点（基準）。判定はこの時点より後の事実、ログ、アプリのプロセスの状態を見る。
/// RecordsSeq は基盤の生の通信の通し番号（この番号より後に出どころがある事実を判定する）。
/// </summary>
public sealed record JudgeBaseline(long RecordsSeq, DateTimeOffset At, string? AppStartedAt, int AppRestartCount);

/// <summary>判定に必要なもの。判定器は、ドライバの事実と、基盤の観測（DB、ログ、プロセス、基盤の水準の HTTP）だけを読む。</summary>
public sealed class JudgeContext
{
    /// <summary>作る。</summary>
    public JudgeContext(IPlatform platform, Run run, JudgeBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(platform);
        Platform = platform;
        Run = run;
        Baseline = baseline;
    }

    /// <summary>基盤とドライバ。</summary>
    public IPlatform Platform { get; }

    /// <summary>基盤。</summary>
    public IFoundation Foundation => Platform.Foundation;

    /// <summary>いまのセッションのドライバ。</summary>
    public IDriver Driver => Platform.Driver;

    /// <summary>証拠の置き場所。</summary>
    public Run Run { get; }

    /// <summary>基準。</summary>
    public JudgeBaseline Baseline { get; }

    /// <summary>設定。</summary>
    public ConfigSet Config => Platform.Config;

    /// <summary>いまの状態を基準として取る。</summary>
    public static async Task<JudgeBaseline> CaptureAsync(IPlatform platform, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var state = await platform.Foundation.AppStateAsync(cancellationToken).ConfigureAwait(false);
        return new JudgeBaseline(platform.Foundation.TrafficSeq(), DateTimeOffset.UtcNow, state.StartedAt, state.RestartCount);
    }

    /// <summary>基準より後に出どころがある送受信の事実。</summary>
    public IReadOnlyList<MessageFact> MessagesSinceBaseline() =>
        Driver.Facts(0).Messages().Where(m => m.Origin.Stream == RawStreams.Traffic && m.Origin.Last > Baseline.RecordsSeq).ToList();

    /// <summary>証拠の JSON を書く。</summary>
    public string Write(string name, JsonNode? node) =>
        Run.WriteText($"evidence/{name}-{Guid.NewGuid().ToString("N")[..8]}.json", node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null");

    /// <summary>証拠の相対パス。</summary>
    public string Rel(string path) => Path.GetRelativePath(Run.Dir, path);
}

/// <summary>判定器。</summary>
public interface IJudge
{
    /// <summary>名前。</summary>
    string Name { get; }

    /// <summary>判定する。</summary>
    Task<JudgeReport> JudgeAsync(JudgeContext context, CancellationToken cancellationToken);
}

/// <summary>
/// 事実を、SQL で調べられる表にする（送信された状態の不変条件、写しの突き合わせ。設計書 第25.3節）。
/// 表と列は、検証設定の SQL（sent_sql、cross_sql、台帳の condition_sql）から参照される約束なので、いままでと同じにする。
/// - sent（アプリから利用者へ）、recv（利用者からアプリへ）：名前の付いた知らせと要求（Socket.IO のイベント）。payload は中身の最初の要素の JSON。
///   seq は事実の通し番号（一意で、送受信の順に増える）。sid はドライバの接続の識別子、socket_id はアプリが付けた識別子、user はいままでどおり空。
/// - acks：返事（Socket.IO の確認応答）。
/// - http：基盤の水準の HTTP のやり取り（seq は生の通信の通し番号）。
/// cross_sql では、アプリの DB の複製を app として添付する。
/// </summary>
public sealed class RecordsDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string? _appCopy;

    private RecordsDatabase(SqliteConnection connection, string? appCopy)
    {
        _connection = connection;
        _appCopy = appCopy;
    }

    /// <summary>接続。</summary>
    public SqliteConnection Connection => _connection;

    /// <summary>いまのセッションの、生の通信の通し番号 sinceSeq より後から作る。withApp なら、アプリの DB の整合の取れた複製を app として添付する。</summary>
    public static Task<RecordsDatabase> BuildAsync(IPlatform platform, long sinceSeq, bool withApp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return BuildAsync(platform, platform.Driver.Facts(0), platform.Foundation.HttpExchanges(sinceSeq, null), sinceSeq, null, withApp, cancellationToken);
    }

    /// <summary>
    /// 渡した事実（あるセッションのすべて）と HTTP のやり取りの、生の通信の通し番号が sinceSeq より後・untilSeq まで（null なら最後まで）から作る。
    /// 過去の試行のレポートを判定し直すときは、そのセッションの事実（<see cref="IPlatform.DriverFor"/>）と範囲を渡す。
    /// </summary>
    public static async Task<RecordsDatabase> BuildAsync(IPlatform platform, IReadOnlyList<Fact> facts, IReadOnlyList<HttpExchange> http, long sinceSeq, long? untilSeq, bool withApp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(http);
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

        // アプリが付けた識別子は、セッションのはじめからの接続の事実で引く（いままでの SocketIds と同じく、最後のもの）
        var appIds = facts.AppIds();
        using var transaction = connection.BeginTransaction();
        foreach (var message in facts.Messages().Where(m => m.Origin.Stream == RawStreams.Traffic && m.Origin.Last > sinceSeq && (untilSeq == null || m.Origin.Last <= untilSeq)))
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            var sid = message.Connection.StartsWith("conn-", StringComparison.Ordinal) ? null : message.Connection;
            var socketId = sid != null && appIds.TryGetValue(sid, out var id) ? id : null;
            var args = message.Payload?.ToJsonString();
            var correlation = long.TryParse(message.Correlation, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ack) ? (object)ack : DBNull.Value;
            if (message.Channel is MessageChannel.Event or MessageChannel.Request)
            {
                var payload = message.Payload is JsonArray array && array.Count > 0 ? array[0]?.ToJsonString() : null;
                if (message.Direction == MessageDirection.FromApp)
                {
                    insert.CommandText = "INSERT INTO sent VALUES ($seq,$ts,$sid,$socket,NULL,$event,$payload,$args,$transport)";
                    insert.Parameters.AddWithValue("$transport", (object?)message.Transport ?? DBNull.Value);
                }
                else
                {
                    insert.CommandText = "INSERT INTO recv VALUES ($seq,$ts,$sid,$socket,NULL,$event,$payload,$args,$ack,$valid)";
                    insert.Parameters.AddWithValue("$ack", correlation);
                    insert.Parameters.AddWithValue("$valid", message.Valid ? 1 : 0);
                }

                insert.Parameters.AddWithValue("$event", (object?)message.Name ?? DBNull.Value);
                insert.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
            }
            else if (message.Channel == MessageChannel.Response)
            {
                insert.CommandText = "INSERT INTO acks VALUES ($seq,$ts,$sid,$socket,$dir,$ack,$args)";
                insert.Parameters.AddWithValue("$dir", message.Direction == MessageDirection.ToApp ? "c2s" : "s2c");
                insert.Parameters.AddWithValue("$ack", correlation);
            }
            else
            {
                continue;
            }

            insert.Parameters.AddWithValue("$seq", message.Seq);
            insert.Parameters.AddWithValue("$ts", message.At.ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$sid", (object?)sid ?? DBNull.Value);
            insert.Parameters.AddWithValue("$socket", (object?)socketId ?? DBNull.Value);
            insert.Parameters.AddWithValue("$args", (object?)args ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }

        foreach (var exchange in http.Where(h => h.Seq > sinceSeq && (untilSeq == null || h.Seq <= untilSeq)))
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO http VALUES ($seq,$ts,$client,$method,$target,$status,$blocked,$rh,$fh)";
            insert.Parameters.AddWithValue("$seq", exchange.Seq);
            insert.Parameters.AddWithValue("$ts", exchange.At.ToString("O", CultureInfo.InvariantCulture));
            insert.Parameters.AddWithValue("$client", exchange.Client);
            insert.Parameters.AddWithValue("$method", exchange.Method);
            insert.Parameters.AddWithValue("$target", exchange.Target);
            insert.Parameters.AddWithValue("$status", exchange.Status);
            insert.Parameters.AddWithValue("$blocked", exchange.Blocked ? 1 : 0);
            insert.Parameters.AddWithValue("$rh", (object?)exchange.RequestHeaders ?? DBNull.Value);
            insert.Parameters.AddWithValue("$fh", (object?)exchange.ForwardedHeaders ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }

        transaction.Commit();
        string? appCopy = null;
        if (withApp)
        {
            appCopy = await platform.Foundation.DbCopyAsync(cancellationToken).ConfigureAwait(false);
            using var attach = connection.CreateCommand();
            attach.CommandText = "ATTACH DATABASE $path AS app";
            attach.Parameters.AddWithValue("$path", new SqliteConnectionStringBuilder { DataSource = appCopy, Mode = SqliteOpenMode.ReadOnly }.DataSource);
            attach.ExecuteNonQuery();
        }

        return new RecordsDatabase(connection, appCopy);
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

/// <summary>計時の補助。</summary>
public static class Timing
{
    /// <summary>経過時間（ミリ秒、小数1桁）。</summary>
    public static double Ms(Stopwatch stopwatch)
    {
        ArgumentNullException.ThrowIfNull(stopwatch);
        return Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1);
    }
}

/// <summary>判定の結果を作る補助。</summary>
public static class Report
{
    /// <summary>実行した判定器の結果。</summary>
    public static JudgeReport Of(string judge, IEnumerable<Finding> findings, Stopwatch stopwatch) =>
        new(judge, true, null, findings.ToList(), Timing.Ms(stopwatch));

    /// <summary>実行しなかった判定器の結果。</summary>
    public static JudgeReport Skip(string judge, string reason) => new(judge, false, reason, [], 0);

    /// <summary>証拠（結果のディレクトリからの相対パス）。</summary>
    public static Evidence Evidence(JudgeContext context, string description, string path)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new(description, context.Rel(path));
    }
}
