using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Util;
using Custos.Web.Lab;
using Custos.Web.Wire;

namespace Custos.Web.Drivers;

/// <summary>
/// Web 群の基盤が、ドライバに渡すもの（<see cref="DriverContext"/>）を作る（アダプタ適合キットの作業指示書 第4.3節）。
/// ドライバに渡すのは、いまのセッションの生の記録を読む口、利用者として話す部品（client、attacker のコンテナ）を呼ぶ口、
/// 管理側からアプリを呼ぶ口（ops のコンテナの http.request。呼び出しは control の流れに残す）、ドライバが書いてよい場所、設定だけ。
/// </summary>
public static class WebDriverContext
{
    /// <summary>いまのセッションのためのものを作る。起動していなければ例外。</summary>
    public static DriverContext Create(Lab.Lab lab, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(lab);
        ArgumentNullException.ThrowIfNull(log);
        var state = lab.State;
        var records = state.RecordsDir;
        var settings = Settings(lab.Config, lab.PublicUrl, state.BuildKind);
        return new DriverContext(
            new WebRawRecords(records),
            new WebUserAgents(lab),
            new WebManagementChannel(lab, Path.Combine(records, "control.jsonl")),
            Path.Combine(lab.Workspace.DataDir, "driver", state.SessionId),
            settings,
            log);
    }

    /// <summary>
    /// 過去のセッションの事実を読むためのもの（過去の試行の証拠を判定し直すとき）。利用者として話す部品と管理側の口は使えない（呼ぶと例外）。
    /// </summary>
    public static DriverContext ForSession(Lab.Lab lab, string session, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(lab);
        ArgumentException.ThrowIfNullOrEmpty(session);
        var records = Path.Combine(lab.Workspace.RecordsDir, session);
        return new DriverContext(
            new WebRawRecords(records),
            new ClosedUserAgents(),
            new ClosedManagementChannel(),
            Path.Combine(lab.Workspace.DataDir, "driver", session),
            Settings(lab.Config, lab.PublicUrl, "past"),
            log);
    }

    /// <summary>ドライバの設定。テスト用API は、app.yaml で http を宣言し、テスト用ビルドで起動しているときだけある。</summary>
    public static DriverSettings Settings(ConfigSet config, Uri publicUrl, string buildKind)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new DriverSettings(
            publicUrl,
            config.Environment.App.SocketIoPath,
            config.Environment.App.ServerPort,
            config.App.TestApi == TestApiMode.Http && buildKind == "test",
            new Dictionary<string, string>(StringComparer.Ordinal));
    }
}

/// <summary>
/// いまのセッションの生の記録を読む口。traffic は記録用のプロキシの raw.jsonl、control は管理側からアプリへの呼び出しの記録（control.jsonl）。
/// app_output は、まだ集めていない（空）。
/// </summary>
public sealed class WebRawRecords : IRawRecords
{
    private readonly string _records;

    /// <summary>セッションの記録のディレクトリを指定して作る。</summary>
    public WebRawRecords(string records)
    {
        _records = records;
    }

    /// <inheritdoc />
    public long LastSeq(string stream)
    {
        var all = Read(stream, 0);
        return all.Count == 0 ? 0 : all[^1].Seq;
    }

    /// <inheritdoc />
    public IReadOnlyList<RawRecord> Read(string stream, long since) => stream switch
    {
        RawStreams.Traffic => RawLogReader.Read(Path.Combine(_records, "raw.jsonl"), since).Select(r => new RawRecord(stream, r.Seq, r.Ts, WebRawJson.ToNode(r))).ToList(),
        RawStreams.Control => ControlLog.Read(Path.Combine(_records, "control.jsonl"), since),
        _ => [],
    };
}

/// <summary>過去のセッションでは、利用者として話せない。</summary>
internal sealed class ClosedUserAgents : IUserAgents
{
    public Task<JsonNode?> CallAsync(string via, string method, JsonObject parameters, TimeSpan timeout, CancellationToken cancellationToken) =>
        throw new CustosException("過去のセッションの事実を読むためのドライバでは、利用者として話せません");
}

/// <summary>過去のセッションでは、管理側からアプリを呼べない。</summary>
internal sealed class ClosedManagementChannel : IManagementChannel
{
    public Task<ManagementResponse> RequestAsync(ManagementPort port, string method, string path, JsonObject? body, TimeSpan timeout, CancellationToken cancellationToken) =>
        throw new CustosException("過去のセッションの事実を読むためのドライバでは、アプリを呼べません");
}

/// <summary>利用者として話す部品を呼ぶ口：honest は client-1、attacker は attacker-1 のコンテナ。</summary>
public sealed class WebUserAgents : IUserAgents
{
    private readonly Lab.Lab _lab;

    /// <summary>作る。</summary>
    public WebUserAgents(Lab.Lab lab)
    {
        _lab = lab;
    }

    /// <inheritdoc />
    public async Task<JsonNode?> CallAsync(string via, string method, JsonObject parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var session = via switch
        {
            DriverUser.Honest => await _lab.ClientAsync(1, cancellationToken).ConfigureAwait(false),
            DriverUser.Attacker => await _lab.AttackerAsync(1, cancellationToken).ConfigureAwait(false),
            _ => throw new CustosException($"知らない部品です：{via}（honest か attacker）"),
        };
        return await session.CallAsync(method, parameters, timeout, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// 管理側からアプリを呼ぶ口：ops のコンテナ（管理側のネットワーク）から http.request で呼ぶ。呼び出しと応答は control.jsonl に残す。
/// </summary>
public sealed class WebManagementChannel : IManagementChannel
{
    private readonly Lab.Lab _lab;
    private readonly ControlLog _log;

    /// <summary>作る。</summary>
    public WebManagementChannel(Lab.Lab lab, string controlLog)
    {
        _lab = lab;
        _log = new ControlLog(controlLog);
    }

    /// <inheritdoc />
    public async Task<ManagementResponse> RequestAsync(ManagementPort port, string method, string path, JsonObject? body, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        var number = port == ManagementPort.Control ? _lab.Config.App.TestApiPort : _lab.Config.Environment.App.ServerPort;
        var request = new JsonObject
        {
            ["url"] = $"http://app:{number.ToString(CultureInfo.InvariantCulture)}{path}",
            ["method"] = method,
            ["timeout_ms"] = (long)timeout.TotalMilliseconds,
        };
        if (body != null)
        {
            request["body"] = body.ToJsonString();
        }

        var ops = await _lab.OpsAsync(cancellationToken).ConfigureAwait(false);
        var response = await ops.CallObjectAsync("http.request", request, timeout + TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        var ok = response["ok"]?.GetValue<bool>() == true;
        var status = ok ? response["status"]?.GetValue<int>() ?? 0 : 0;
        var text = ok ? response["body"]?.GetValue<string>() : response["error"]?.ToString();
        JsonNode? json = null;
        if (ok && text != null)
        {
            try
            {
                json = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                json = null;
            }
        }

        var seq = _log.Append(port, method, path, body, status, text);
        return new ManagementResponse(status, json, text, seq);
    }
}

/// <summary>管理側からアプリへの呼び出しの記録（control.jsonl。1行1件、通し番号つき）。</summary>
public sealed class ControlLog
{
    private static readonly object Gate = new();
    private readonly string _path;

    /// <summary>ファイルを指定して作る。</summary>
    public ControlLog(string path)
    {
        _path = path;
    }

    /// <summary>1件を残し、通し番号を返す。</summary>
    public long Append(ManagementPort port, string method, string path, JsonObject? body, int status, string? text)
    {
        lock (Gate)
        {
            var seq = File.Exists(_path) ? File.ReadLines(_path).Count() + 1 : 1;
            var line = new JsonObject
            {
                ["seq"] = seq,
                ["ts"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["port"] = port == ManagementPort.Control ? "control" : "app",
                ["method"] = method,
                ["path"] = path,
                ["request"] = body?.DeepClone(),
                ["status"] = status,
                ["response"] = text == null ? null : text.Length > 4096 ? text[..4096] : text,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? ".");
            File.AppendAllText(_path, line.ToJsonString() + "\n", new UTF8Encoding(false));
            return seq;
        }
    }

    /// <summary>通し番号が since より後の記録。</summary>
    public static IReadOnlyList<RawRecord> Read(string path, long since)
    {
        var list = new List<RawRecord>();
        if (!File.Exists(path))
        {
            return list;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            JsonObject? obj;
            try
            {
                obj = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (obj?["seq"]?.GetValue<long>() is { } seq && seq > since)
            {
                var at = DateTimeOffset.TryParse(obj["ts"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts) ? ts : DateTimeOffset.MinValue;
                list.Add(new RawRecord(RawStreams.Control, seq, at, obj));
            }
        }

        return list;
    }
}
