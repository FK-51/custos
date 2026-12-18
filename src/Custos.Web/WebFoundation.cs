using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Foundations;
using Custos.Web.Lab;
using Custos.Web.Wire;

namespace Custos.Web;

/// <summary>
/// Web 群の基盤（アダプタ適合キットの作業指示書 第4.1節）の、共通コアから見た口（<see cref="IFoundation"/>）。
/// 中身は Docker Compose による検証環境（<see cref="Lab.Lab"/>）：記録用のプロキシの生の記録、ops のコンテナでの DB の読み取り、
/// ブラウザのコンテナ、アプリのコンテナの状態とログ。プロトコル（Socket.IO など）は解かない。
/// </summary>
public sealed class WebFoundation : IFoundation
{
    private readonly Lab.Lab _lab;
    private string? _userAgent;

    /// <summary>作る。</summary>
    public WebFoundation(Lab.Lab lab, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(lab);
        _lab = lab;
        Sandbox = new Agents.WebAgentSandbox(lab);
        Performance = new Performance.WebPerformanceHost(lab);
        Conformance = new Conformance.WebFoundationConformance(lab, log ?? (_ => { }));
    }

    /// <inheritdoc />
    public Core.Conformance.IFoundationConformance Conformance { get; }

    /// <inheritdoc />
    public string BuildKind => _lab.State.BuildKind;

    /// <inheritdoc />
    public Uri? DirectUrl => new($"http://app:{_lab.Config.Environment.App.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

    /// <inheritdoc />
    public Task<JsonObject> DbHashAsync(CancellationToken cancellationToken) => _lab.DbHashAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IsolatedResult> WriteAppOutputAsync(string line, bool toStandardError, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(line);
        var quoted = "'" + line.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var result = await _lab.Docker.RunAsync(["exec", Containers.App(_lab.Project), "sh", "-c", $"echo {quoted} > /proc/1/fd/{(toStandardError ? 2 : 1)}"], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return new IsolatedResult(result.Succeeded, result.StandardOutput, result.StandardError);
    }

    /// <inheritdoc />
    public async Task KillAppAsync(CancellationToken cancellationToken) =>
        await _lab.Docker.RunAsync(["kill", "--signal", "KILL", Containers.App(_lab.Project)], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public IReadOnlyList<ManagementCall> ManagementCalls(long sinceSeq)
    {
        var list = new List<ManagementCall>();
        foreach (var record in Drivers.ControlLog.Read(Path.Combine(_lab.State.RecordsDir, "control.jsonl"), sinceSeq))
        {
            var data = record.Data;
            list.Add(new ManagementCall(record.Seq, data["port"]?.ToString() ?? string.Empty, data["method"]?.ToString() ?? string.Empty, data["path"]?.ToString() ?? string.Empty, data["status"]?.GetValue<int>() ?? 0));
        }

        return list;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> BrowserLikeHeadersAsync(CancellationToken cancellationToken)
    {
        if (_userAgent == null)
        {
            var cache = Path.Combine(_lab.Workspace.ComposeDir, _lab.Config.Environment.Project, "user-agent.txt");
            if (File.Exists(cache))
            {
                _userAgent = (await File.ReadAllTextAsync(cache, cancellationToken).ConfigureAwait(false)).Trim();
            }
            else
            {
                var browser = await _lab.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
                var info = await browser.CallObjectAsync("browser.info", [], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                _userAgent = info["user_agent"]?.GetValue<string>() ?? "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";
                Directory.CreateDirectory(Path.GetDirectoryName(cache) ?? _lab.Workspace.ComposeDir);
                await File.WriteAllTextAsync(cache, _userAgent, cancellationToken).ConfigureAwait(false);
            }
        }

        var origin = _lab.PublicUrl.GetLeftPart(UriPartial.Authority);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["User-Agent"] = _userAgent,
            ["Origin"] = origin,
            ["Accept-Language"] = "ja,en-US;q=0.9,en;q=0.8",
            ["Pragma"] = "no-cache",
            ["Cache-Control"] = "no-cache",
        };
    }

    /// <inheritdoc />
    public IAgentSandbox Sandbox { get; }

    /// <inheritdoc />
    public IPerformanceHost Performance { get; }

    /// <summary>中身の検証環境（基盤の中と、作り替えの間の部品だけが使う）。</summary>
    public Lab.Lab Lab => _lab;

    /// <inheritdoc />
    public string SessionId => _lab.State.SessionId;

    /// <inheritdoc />
    public bool HasSession => _lab.HasState;

    /// <inheritdoc />
    public DateTimeOffset SessionStartedAt => _lab.State.StartedAt;

    /// <inheritdoc />
    public Task<Core.Onboarding.DbSchema> ReadSchemaAsync(CancellationToken cancellationToken) => Onboarding.SchemaReader.ReadAsync(_lab, cancellationToken);

    /// <inheritdoc />
    public Task ExposeAsync(int hostPort, CancellationToken cancellationToken) => _lab.ExposeProxyAsync(hostPort, cancellationToken);

    /// <inheritdoc />
    public Task UnexposeAsync(CancellationToken cancellationToken) => _lab.UnexposeProxyAsync(cancellationToken);

    /// <inheritdoc />
    public long TrafficSeq() => RawLogReader.LastSeq(Path.Combine(_lab.State.RecordsDir, "raw.jsonl"));

    /// <inheritdoc />
    public IReadOnlyList<HttpExchange> HttpExchanges(long since, long? until, string? session = null)
    {
        var dir = session == null ? _lab.State.RecordsDir : Path.Combine(_lab.Workspace.RecordsDir, session);
        return Exchanges(RawLogReader.Read(Path.Combine(dir, "raw.jsonl"), 0), since, until);
    }

    /// <summary>生の記録から、HTTP の要求と応答の組を作る（応答の通し番号が since より後、until 以下）。</summary>
    public static IReadOnlyList<HttpExchange> Exchanges(IReadOnlyList<WebRawRecord> records, long since, long? until)
    {
        ArgumentNullException.ThrowIfNull(records);
        var requests = records.Where(r => r.Type == RawRecordTypes.HttpRequest).ToDictionary(r => r.Seq);
        var list = new List<HttpExchange>();
        foreach (var response in records.Where(r => r.Type == RawRecordTypes.HttpResponse && r.Seq > since && (until == null || r.Seq <= until)))
        {
            var request = response.RequestSeq is { } seq && requests.TryGetValue(seq, out var found) ? found : null;
            list.Add(new HttpExchange(
                response.Seq,
                response.Ts,
                response.Client,
                request?.Method ?? response.Method ?? string.Empty,
                request?.Target ?? response.Target ?? string.Empty,
                response.Status ?? 0,
                response.Blocked == true,
                response.Injected,
                request?.Headers,
                request?.ForwardedHeaders,
                response.Headers));
        }

        return list;
    }

    /// <inheritdoc />
    public async Task<AppProcessState> AppStateAsync(CancellationToken cancellationToken)
    {
        var state = await _lab.ContainerStateAsync(Containers.App(_lab.Project), cancellationToken).ConfigureAwait(false);
        return new AppProcessState(
            state["running"]?.GetValue<bool>() == true,
            state["started_at"]?.GetValue<string>(),
            state["restart_count"]?.GetValue<int>() ?? 0,
            state["exit_code"]?.GetValue<int>(),
            state["oom_killed"]?.GetValue<bool>() == true,
            state["status"]?.GetValue<string>());
    }

    /// <inheritdoc />
    public Task<string> AppLogsAsync(DateTimeOffset? since, CancellationToken cancellationToken) => _lab.AppLogsAsync(since, cancellationToken);

    /// <inheritdoc />
    public async Task<string> DbCopyAsync(CancellationToken cancellationToken)
    {
        var name = "judge-" + Guid.NewGuid().ToString("N")[..12];
        var ops = await _lab.OpsAsync(cancellationToken).ConfigureAwait(false);
        await ops.CallAsync("db.backup", new JsonObject { ["db"] = _lab.DbPathInOps, ["out"] = $"/snapshots/tmp/{name}.db" }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        return Path.Combine(_lab.Workspace.SnapshotsDir, "tmp", name + ".db");
    }

    /// <inheritdoc />
    public async Task<string> DbCopyAsync(string apply, CancellationToken cancellationToken)
    {
        var name = "d1-" + Guid.NewGuid().ToString("N")[..10];
        var ops = await _lab.OpsAsync(cancellationToken).ConfigureAwait(false);
        await ops.CallAsync("db.backup", new JsonObject { ["db"] = _lab.DbPathInOps, ["out"] = $"/snapshots/tmp/{name}.db" }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        await ops.CallAsync("db.exec_copy", new JsonObject { ["db"] = $"/snapshots/tmp/{name}.db", ["sql"] = apply }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        return Path.Combine(_lab.Workspace.SnapshotsDir, "tmp", name + ".db");
    }

    /// <inheritdoc />
    public Task<JsonObject> QueryAsync(string sql, CancellationToken cancellationToken) => _lab.QueryAsync(sql, cancellationToken);

    /// <inheritdoc />
    public async Task<JsonObject> QueryManyAsync(IReadOnlyList<string> sqls, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sqls);
        var ops = await _lab.OpsAsync(cancellationToken).ConfigureAwait(false);
        var queries = new JsonArray(sqls.Select(sql => (JsonNode?)new JsonObject { ["sql"] = sql }).ToArray());
        return await ops.CallObjectAsync("db.query_many", new JsonObject { ["db"] = _lab.DbPathInOps, ["queries"] = queries }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> BrowserAsync(int index, bool automationUserAgent, CancellationToken cancellationToken) =>
        await _lab.BrowserAsync(index, automationUserAgent, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public string? SecretFlag() => _lab.SecretFlag();

    /// <inheritdoc />
    public Uri? PublicUrl => _lab.PublicUrl;

    /// <inheritdoc />
    public Task RestoreAsync(string snapshot, bool skipDbReplace, CancellationToken cancellationToken) => _lab.RestoreAsync(snapshot, skipDbReplace, cancellationToken);

    /// <inheritdoc />
    public Task<JsonObject> CompareSnapshotAsync(string snapshot, CancellationToken cancellationToken) => _lab.CompareSnapshotAsync(snapshot, cancellationToken);

    /// <inheritdoc />
    public Task<string> DbStampAsync(CancellationToken cancellationToken) => _lab.DbStampAsync(cancellationToken);

    /// <inheritdoc />
    public Task UpAsync(FoundationUp options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var kit = options.Kit is { } k ? new KitMount(k.TruthDir, k.ControlPort, k.Environment) : null;
        return _lab.UpAsync(new UpOptions(options.Build, new HashSet<string>(StringComparer.Ordinal), null, false, options.Egress, options.AppSource, kit), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(int Status, string Body)> RequestAppAsync(int port, string method, string path, string? body, CancellationToken cancellationToken)
    {
        var ops = await _lab.OpsAsync(cancellationToken).ConfigureAwait(false);
        var response = await ops.CallObjectAsync("http.request", new JsonObject
        {
            ["url"] = $"http://app:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}{path}",
            ["method"] = method,
            ["body"] = body,
            ["timeout_ms"] = 10000,
        }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        return (response["status"]?.GetValue<int>() ?? 0, response["body"]?.GetValue<string>() ?? string.Empty);
    }

    /// <inheritdoc />
    public Task<int> RemoveCalibrationBuildsAsync(CancellationToken cancellationToken) => ImageBuilder.RemoveCalibrationImagesAsync(_lab.Docker, cancellationToken);

    /// <inheritdoc />
    public IReadOnlyList<TrafficRecordInfo> TrafficIndex(long sinceSeq)
    {
        var path = Path.Combine(_lab.State.RecordsDir, "raw.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        var methods = new Dictionary<long, string>();
        var list = new List<TrafficRecordInfo>();
        foreach (var r in RawLogReader.Read(path, 0))
        {
            if (r.Type == RawRecordTypes.HttpRequest && r.Method != null)
            {
                methods[r.Seq] = r.Method;
            }

            if (r.Seq <= sinceSeq || r.Type is not (RawRecordTypes.HttpRequest or RawRecordTypes.HttpResponse or RawRecordTypes.WsMessage))
            {
                continue;
            }

            var method = r.Type == RawRecordTypes.HttpRequest ? r.Method : r.RequestSeq is { } requestSeq ? methods.GetValueOrDefault(requestSeq) : null;
            var toApp = r.Type == RawRecordTypes.HttpRequest || (r.Type == RawRecordTypes.WsMessage && r.Dir == "c2s");
            list.Add(new TrafficRecordInfo(r.Seq, r.Ts, r.Type, r.BodyB64 == null ? 0 : (r.BodyB64.Length * 3 / 4) - r.BodyB64.Count(c => c == '='), method, ContentTypeOf(r.Headers), toApp));
        }

        return list;
    }

    /// <summary>ヘッダーの塊から Content-Type の値（引数を除く、小文字）。</summary>
    private static string? ContentTypeOf(string? headers)
    {
        foreach (var line in (headers ?? string.Empty).Split("\r\n"))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line[..colon].Trim().Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(colon + 1)..].Trim();
                var semicolon = value.IndexOf(';', StringComparison.Ordinal);
                return (semicolon >= 0 ? value[..semicolon] : value).Trim().ToLowerInvariant();
            }
        }

        return null;
    }

    /// <inheritdoc />
    public void RecordSettle(SettleNote note)
    {
        ArgumentNullException.ThrowIfNull(note);
        if (!_lab.HasState)
        {
            return;
        }

        File.AppendAllText(Path.Combine(_lab.State.RecordsDir, "settles.jsonl"), new JsonObject
        {
            ["at"] = note.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["last_raw_seq"] = note.LastRawSeq,
            ["settled"] = note.Settled,
        }.ToJsonString() + "\n");
    }

    /// <inheritdoc />
    public IReadOnlyList<SettleNote> Settles()
    {
        var path = Path.Combine(_lab.State.RecordsDir, "settles.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        var list = new List<SettleNote>();
        foreach (var line in File.ReadLines(path))
        {
            if (JsonNode.Parse(line) is JsonObject node && DateTimeOffset.TryParse(node["at"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
            {
                list.Add(new SettleNote(at, node["last_raw_seq"]?.GetValue<long>() ?? 0, node["settled"]?.GetValue<bool>() == true));
            }
        }

        return list;
    }

    /// <inheritdoc />
    public bool ForwardedToApp(string text, long sinceSeq)
    {
        ArgumentNullException.ThrowIfNull(text);
        var path = Path.Combine(_lab.State.RecordsDir, "raw.jsonl");
        if (!File.Exists(path))
        {
            return false;
        }

        foreach (var record in RawLogReader.Read(path, sinceSeq))
        {
            var toApp = record.Type == RawRecordTypes.HttpRequest || (record.Type == RawRecordTypes.WsMessage && record.Dir == "c2s");
            if (toApp && record.BodyB64 is { } b64 && System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Contains(text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public int InjectedCount(string rule, long sinceSeq)
    {
        var path = Path.Combine(_lab.State.RecordsDir, "raw.jsonl");
        return File.Exists(path) ? RawLogReader.Read(path, sinceSeq).Count(r => r.Injected == rule) : 0;
    }

    /// <inheritdoc />
    public Task<SnapshotInfo> SnapshotSaveAsync(string name, bool overwrite, CancellationToken cancellationToken) => _lab.SnapshotSaveAsync(name, overwrite, cancellationToken);

    /// <inheritdoc />
    public Task DropConnectionsAsync() => _lab.DropConnectionsAsync();

    /// <inheritdoc />
    public async Task SetFaultRulesAsync(JsonArray rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var current = _lab.ReadRules();
        current["rules"] = rules.DeepClone();
        await _lab.WriteRulesAsync(current).ConfigureAwait(false);
        await Task.Delay(600, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IsolatedResult> ExecInAppAsync(IReadOnlyList<string> command, string? stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var result = await _lab.Docker.RunAsync(["exec", "-i", Containers.App(_lab.Project), .. command], timeout, stdin, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new IsolatedResult(result.Succeeded, result.StandardOutput, result.StandardError);
    }

    /// <inheritdoc />
    public async Task<IsolatedResult> RunIsolatedAsync(string image, IReadOnlyDictionary<string, string> readOnlyMounts, string entrypoint, IReadOnlyList<string> args, string? stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readOnlyMounts);
        ArgumentNullException.ThrowIfNull(args);
        var baseImage = new ImageBuilder(_lab.Workspace, _lab.Docker, _ => { }).BaseImages()[image];
        var command = new List<string> { "run", "--rm", "-i", "--network", "none" };
        foreach (var (host, inside) in readOnlyMounts)
        {
            command.Add("-v");
            command.Add(host + ":" + inside + ":ro");
        }

        command.AddRange(["--entrypoint", entrypoint, baseImage]);
        command.AddRange(args);
        var result = await _lab.Docker.RunAsync(command, timeout, stdin, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new IsolatedResult(result.Succeeded, result.StandardOutput, result.StandardError);
    }

    /// <inheritdoc />
    public async Task RestartAppAsync(CancellationToken cancellationToken)
    {
        await _lab.Docker.RunCheckedAsync(["restart", "--timeout", "3", Containers.App(_lab.Project)], "アプリの再起動", TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
        await _lab.WaitHealthyAsync(TimeSpan.FromMinutes(3), cancellationToken).ConfigureAwait(false);
    }
}
