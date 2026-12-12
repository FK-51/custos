using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Web.Wire;

namespace Custos.Agent.Proxy;

/// <summary>
/// 記録の書き出し。基盤の生の記録（raw.jsonl：プロトコルを解釈しない単位。アダプタ適合キットの作業指示書 タスク3の2）を書き、
/// プロトコルの経路の生の通信を raw/ に残し、状態（最後に生の記録を書いた時刻、開いている接続と要求の数、読み込んだ規則の版）を activity.json に書く。
/// 完了待ちの「動き」の判断（生存確認を除くなど）は、プロトコルを知るドライバが生の記録から行う。
/// </summary>
public sealed class RecordSink : IDisposable
{
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly RawLogWriter _rawLog;
    private readonly Dictionary<string, FileStream> _raw = new(StringComparer.Ordinal);
    private DateTimeOffset _lastActivity = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastActivityWrite = DateTimeOffset.MinValue;
    private int _openConnections;
    private int _openWebSockets;
    private int _inflight;
    private readonly Timer _timer;

    /// <summary>記録のディレクトリを指定して作る。</summary>
    public RecordSink(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "raw"));
        _rawLog = new RawLogWriter(Path.Combine(dir, "raw.jsonl"));
        _timer = new Timer(_ => WriteActivity(force: true), null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
    }

    /// <summary>生の記録を1単位書き、最後に書いた時刻を進める。通し番号を返す。</summary>
    public long WriteRawRecord(WebRawRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        long seq;
        lock (_gate)
        {
            seq = _rawLog.Append(record);
            _lastActivity = DateTimeOffset.UtcNow;
        }

        WriteActivity(force: false);
        return seq;
    }

    /// <summary>動きがあったことだけを記録する（記録の行は書かない）。</summary>
    public void Touch()
    {
        lock (_gate)
        {
            _lastActivity = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>生の通信を追記する。</summary>
    public void WriteRaw(long conn, string dir, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            var key = conn.ToString(CultureInfo.InvariantCulture) + "-" + dir;
            if (!_raw.TryGetValue(key, out var stream))
            {
                stream = new FileStream(Path.Combine(_dir, "raw", key + ".bin"), FileMode.Append, FileAccess.Write, FileShare.Read);
                _raw[key] = stream;
            }

            stream.Write(data);
            stream.Flush();
        }
    }

    /// <summary>生の通信のファイルを閉じる。</summary>
    public void CloseRaw(long conn)
    {
        lock (_gate)
        {
            foreach (var dir in new[] { "c2s", "s2c" })
            {
                var key = conn.ToString(CultureInfo.InvariantCulture) + "-" + dir;
                if (_raw.Remove(key, out var stream))
                {
                    stream.Dispose();
                }
            }
        }
    }

    /// <summary>接続の数を増減する。</summary>
    public void Connections(int delta)
    {
        Interlocked.Add(ref _openConnections, delta);
    }

    /// <summary>WebSocket の数を増減する。</summary>
    public void WebSockets(int delta)
    {
        Interlocked.Add(ref _openWebSockets, delta);
    }

    /// <summary>処理中の要求の数を増減する。</summary>
    public void Inflight(int delta)
    {
        Interlocked.Add(ref _inflight, delta);
        Touch();
    }

    private int _rulesVersion;

    /// <summary>読み込んだ規則の版（管理側が、規則が効いたことを確かめるのに使う）。</summary>
    public void SetRulesVersion(int version)
    {
        Volatile.Write(ref _rulesVersion, version);
        WriteActivity(force: true);
    }

    private void WriteActivity(bool force)
    {
        JsonObject snapshot;
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && now - _lastActivityWrite < TimeSpan.FromMilliseconds(50))
            {
                return;
            }

            _lastActivityWrite = now;
            snapshot = new JsonObject
            {
                ["last_activity"] = _lastActivity.ToString("O", CultureInfo.InvariantCulture),
                ["raw_last_seq"] = _rawLog.LastSeq,
                ["open_connections"] = Volatile.Read(ref _openConnections),
                ["open_websockets"] = Volatile.Read(ref _openWebSockets),
                ["inflight"] = Volatile.Read(ref _inflight),
                ["rules_version"] = Volatile.Read(ref _rulesVersion),
                ["written_at"] = now.ToString("O", CultureInfo.InvariantCulture),
            };
        }

        var temp = Path.Combine(_dir, $"activity.json.{Environment.ProcessId}.tmp");
        try
        {
            File.WriteAllText(temp, snapshot.ToJsonString());
            File.Move(temp, Path.Combine(_dir, "activity.json"), overwrite: true);
        }
        catch (IOException)
        {
            // 次の書き込みでやり直す
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _timer.Dispose();
        WriteActivity(force: true);
        lock (_gate)
        {
            _rawLog.Dispose();
            foreach (var stream in _raw.Values)
            {
                stream.Dispose();
            }

            _raw.Clear();
        }
    }
}
