using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Conformance;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Results;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Drivers.WebSocketIO;
using Custos.Drivers.WebSocketIO.Wire;
using Custos.Web.Drivers;
using Custos.Web.SocketIO.Conformance;
using Custos.Web.Docker;
using Custos.Web.Lab;
using Custos.Verification.Scenarios;
using Custos.Verification.State;
using Custos.Verification;

namespace Custos.Web.SocketIO.Adapter;

/// <summary>
/// Web（Node.js + Socket.IO + SQLite）向けのアダプタ（設計書 第14.6節）。app.yaml の adapter が web-socketio のときに使う。
/// 検証環境は Docker のコンテナで組み（<see cref="Lab.Lab"/>）、利用者側の通信は記録用のプロキシを通し、状態は DB・通信・画面から読む。
/// コマンドの処理（共通コア）は、<see cref="IPlatformAdapter"/> を通してだけ、ここにある部品を使う。
/// </summary>
public sealed class WebSocketIOAdapter : IPlatformAdapter, IPlatform
{
    /// <summary>app.yaml の adapter に書く名前。</summary>
    public const string AdapterName = "web-socketio";

    private readonly string? _dockerHost;
    private Lab.Lab? _lab;
    private WebSocketIODriver? _driver;
    private string? _driverSession;
    private WebFoundation? _foundation;

    /// <summary>作る。検証環境（Docker への接続）は、初めて使うときに作る。dockerHost を省くと、環境変数 DOCKER_HOST か colima の custos プロファイルのソケット。</summary>
    public WebSocketIOAdapter(Workspace workspace, ConfigSet config, string? dockerHost, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(log);
        Workspace = workspace;
        Config = config;
        Log = log;
        _dockerHost = dockerHost;
        Environment = new WebEnvironment(this);
        Conformance = new WebConformanceSuite(this);
        Judging = new WebJudging(this);
        Reproduction = new WebReproduction(this);
        Agents = new WebAgentRoles(this);
        Calibration = new WebCalibration(this);
        Performance = new WebPerformance(this);
        Onboarding = new WebOnboarding(this);
    }

    /// <inheritdoc />
    public IOnboarding? Onboarding { get; }

    /// <inheritdoc />
    public string Name => AdapterName;

    /// <inheritdoc />
    public IVerificationEnvironment Environment { get; }

    /// <inheritdoc />
    public IConformanceSuite Conformance { get; }

    /// <inheritdoc />
    public IMachineJudging? Judging { get; }

    /// <inheritdoc />
    public IReproduction? Reproduction { get; }

    /// <inheritdoc />
    public IAgentRoles? Agents { get; }

    /// <inheritdoc />
    public ICalibration? Calibration { get; }

    /// <inheritdoc />
    public IPerformance? Performance { get; }

    /// <inheritdoc />
    public IDriver? Driver => CurrentDriver;

    /// <summary>いまのセッションのドライバ（Web 群の基盤が渡すものだけを使う。起動していなければ null）。セッションが変われば作り直す。</summary>
    internal WebSocketIODriver? CurrentDriver
    {
        get
        {
            if (!Lab.HasState)
            {
                return null;
            }

            var session = Lab.State.SessionId;
            if (_driver == null || _driverSession != session)
            {
                _driver = new WebSocketIODriver(WebDriverContext.Create(Lab, Log));
                _driverSession = session;
            }

            return _driver;
        }
    }

    /// <summary>検証環境（初めて使うときに作る）。作り替えの間だけ、Lab から基盤とドライバ（IPlatform）を引けるようにする。</summary>
    internal Lab.Lab Lab
    {
        get
        {
            if (_lab == null)
            {
                _lab = new Lab.Lab(Workspace, Config, new DockerCli(Workspace.DockerConfigDir, _dockerHost ?? DefaultDockerHost()), Log);
                LabPlatforms.Register(_lab, this);
            }

            return _lab;
        }
    }

    /// <inheritdoc />
    IFoundation IPlatform.Foundation => _foundation ??= new WebFoundation(Lab);

    /// <inheritdoc />
    IDriver IPlatform.Driver => CurrentDriver ?? throw new CustosException("検証環境が起動していません。custos up を先に実行してください");

    /// <inheritdoc />
    IDriver IPlatform.DriverFor(string session) => new WebSocketIODriver(WebDriverContext.ForSession(Lab, session, Log));

    /// <inheritdoc />
    ConfigSet IPlatform.Config => Config;

    /// <inheritdoc />
    Workspace IPlatform.Workspace => Workspace;

    /// <inheritdoc />
    Action<string> IPlatform.Log => Log;

    /// <summary>場所。</summary>
    internal Workspace Workspace { get; }

    /// <summary>設定。</summary>
    internal ConfigSet Config { get; }

    /// <summary>進み具合を書く。</summary>
    internal Action<string> Log { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_lab != null)
        {
            await _lab.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>colima の custos プロファイルのソケット（環境変数 DOCKER_HOST がなければ）。</summary>
    private static string? DefaultDockerHost()
    {
        var env = System.Environment.GetEnvironmentVariable("DOCKER_HOST");
        if (!string.IsNullOrEmpty(env))
        {
            return env;
        }

        var colima = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".colima", "custos", "docker.sock");
        return File.Exists(colima) ? "unix://" + colima : null;
    }
}

/// <summary>検証環境（Docker のコンテナ、記録用のプロキシ、コンテナの中の部品）。</summary>
internal sealed class WebEnvironment : IVerificationEnvironment, IFactsDiagnostics
{
    private readonly WebSocketIOAdapter _adapter;

    public WebEnvironment(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public EnvironmentInfo? Current => _adapter.Lab.HasState ? Info(_adapter.Lab.State) : null;

    public IReadOnlyList<string> Components { get; } = ["client", "attacker", "browser", "ops"];

    public async Task<EnvironmentInfo> UpAsync(EnvironmentOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var state = await _adapter.Lab.UpAsync(new UpOptions(options.BuildKind, options.Breakage, options.Profile, options.Rebuild, options.Egress), cancellationToken).ConfigureAwait(false);
        return Info(state);
    }

    public Task DownAsync(CancellationToken cancellationToken) => _adapter.Lab.DownAsync(cancellationToken);

    public async Task<JsonObject> StatusAsync(CancellationToken cancellationToken)
    {
        var lab = _adapter.Lab;
        var state = lab.State;
        var containers = new JsonObject();
        foreach (var name in new[] { Containers.App(state.Project), Containers.Edge(state.Project), Containers.Ops(state.Project), Containers.Client(state.Project, 1), Containers.Attacker(state.Project, 1), Containers.Browser(state.Project, 1), Containers.Sandbox(state.Project) })
        {
            containers[name] = await lab.ContainerStateAsync(name, cancellationToken).ConfigureAwait(false);
        }

        var activity = lab.Records.Activity();
        return new JsonObject
        {
            ["project"] = state.Project,
            ["session"] = state.SessionId,
            ["build"] = state.BuildKind,
            ["app_image"] = state.AppImage,
            ["breakage"] = new JsonArray(state.Breakage.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray()),
            ["profile"] = state.Profile,
            ["records"] = state.RecordsDir,
            ["proxy"] = new JsonObject
            {
                ["last_activity"] = activity.LastActivity.ToString("O", CultureInfo.InvariantCulture),
                ["last_seq"] = activity.LastSeq,
                ["open_connections"] = activity.OpenConnections,
                ["open_websockets"] = activity.OpenWebSockets,
            },
            ["containers"] = containers,
        };
    }

    public Task<SettleResult> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken) =>
        PlatformControl.SettleAsync(_adapter, quiet, timeout, cancellationToken);

    public Task<SnapshotInfo> SnapshotSaveAsync(string name, bool overwrite, CancellationToken cancellationToken) =>
        _adapter.Lab.SnapshotSaveAsync(name, overwrite, cancellationToken);

    public IReadOnlyList<SnapshotInfo> Snapshots() =>
        Directory.EnumerateFiles(_adapter.Workspace.SnapshotsDir, "*.json").Order(StringComparer.Ordinal)
            .Select(file => Json.Deserialize<SnapshotInfo>(File.ReadAllText(file)))
            .ToList();

    public Task<JsonObject> ResetAsync(string snapshot, CancellationToken cancellationToken) =>
        PlatformControl.ResetAsync(_adapter, snapshot, skipDbReplace: false, cancellationToken);

    public Task<ScenarioResult> RunScenarioAsync(Run? run, Scenario scenario, CancellationToken cancellationToken) =>
        new ScenarioRunner(_adapter.Lab.Platform(), run, _adapter.Log).RunAsync(scenario, cancellationToken);

    public async Task<StateReport> ReadStateAsync(IReadOnlyList<StateKey> keys, string page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var lab = _adapter.Lab;
        var reader = new StateReader(lab.Platform());

        // 画面から読むキーがあるときだけ、ブラウザにつなぐ
        var browser = keys.Any(k => k.Source is DomSource) ? await lab.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false) : null;
        var results = await reader.ReadAsync(keys, browser, page, cancellationToken).ConfigureAwait(false);
        return new StateReport(StateReader.Format(results), results.All(r => r.Ok && r.TypeErrors.Count == 0));
    }

    public IEnumerable<string> FormatRecords(RecordQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Format(_adapter.Lab.Records.Read(query.Since), query);
    }

    public Task<string> AppLogsAsync(CancellationToken cancellationToken) => _adapter.Lab.AppLogsAsync(null, cancellationToken);

    public IReadOnlyList<string> Facts(long since, bool check, string? session = null)
    {
        var driver = session != null
            ? ((IPlatform)_adapter).DriverFor(session)
            : _adapter.CurrentDriver ?? throw new CustosException("検証環境が起動していません。custos up を先に実行してください");
        var facts = driver.Facts(since);
        var lines = facts.Select(FactLog.Serialize).ToList();
        if (check)
        {
            var legacy = session != null ? new Custos.Web.Records.RecordStore(Path.Combine(_adapter.Workspace.RecordsDir, session)).Read() : _adapter.Lab.Records.Read();
            var result = FactsComparison.Compare(legacy, driver.Facts(0));
            lines.Add($"# いままでの記録 {result.Legacy} 行、事実 {result.Facts} 件：{(result.Same ? "1対1で一致" : $"不一致（事実にない行 {result.Missing.Count}、記録にない事実 {result.Extra.Count}）")}");
            lines.AddRange(result.Missing.Take(20).Select(k => "# 事実にない行：" + k));
            lines.AddRange(result.Extra.Take(20).Select(k => "# 記録にない事実：" + k));
        }

        return lines;
    }

    public async Task<JsonNode?> CallAsync(string component, string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        var lab = _adapter.Lab;
        var session = component switch
        {
            "client" => await lab.ClientAsync(1, cancellationToken).ConfigureAwait(false),
            "attacker" => await lab.AttackerAsync(1, cancellationToken).ConfigureAwait(false),
            "browser" => await lab.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false),
            "ops" => await lab.OpsAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new CustosException($"知らない部品です：{component}"),
        };
        return await session.CallAsync(method, parameters, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>記録を1件1行にする。All でなければ、Socket.IO のイベント（読み解けたもの）だけ。</summary>
    private static IEnumerable<string> Format(IReadOnlyList<RecordEntry> entries, RecordQuery query)
    {
        foreach (var entry in entries)
        {
            if (!query.All && !(entry.Kind == "eio" && entry.Sio is not null and not "pending"))
            {
                continue;
            }

            if (query.EventName != null && entry.EventName != query.EventName)
            {
                continue;
            }

            if (query.Raw)
            {
                yield return RecordJson.Serialize(entry);
                continue;
            }

            var args = entry.Args?.ToJsonString() ?? string.Empty;
            if (args.Length > 300)
            {
                args = args[..300] + "…";
            }

            var what = entry.Kind switch
            {
                "eio" => $"{entry.Sio} {entry.EventName} {args}{(entry.Ack is { } ack ? $" ack={ack}" : string.Empty)}{(entry.Valid == false ? " [invalid: " + entry.Error + "]" : string.Empty)}",
                "http" => $"{entry.Method} {entry.Target} -> {entry.Status}{(entry.Blocked == true ? " [blocked]" : string.Empty)}",
                _ => $"{entry.Kind} {entry.Event} {entry.Error}",
            };
            yield return $"{entry.Seq,6} {entry.Ts:HH:mm:ss.fff} c{entry.Conn} {entry.Client,-15} {entry.Sid ?? "-",-22} {entry.Transport ?? "-",-9} {entry.Dir ?? "-",-3} {what}";
        }
    }

    private EnvironmentInfo Info(LabState state) =>
        new(state.Project, state.SessionId, state.BuildKind, state.AppImage, state.RecordsDir, state.Breakage, state.Profile, _adapter.Lab.PublicUrl);
}

/// <summary>適合テスト（A〜F。項目は <see cref="WebConformance"/>）。</summary>
internal sealed class WebConformanceSuite : IConformanceSuite
{
    private readonly WebSocketIOAdapter _adapter;

    public WebConformanceSuite(WebSocketIOAdapter adapter)
    {
        _adapter = adapter;
    }

    public IReadOnlyList<string> Breakages => ComposeWriter.Breaks.All;

    public IReadOnlyDictionary<string, IReadOnlyList<string>> BreakageExpectations => WebConformance.BreakageExpectations;

    public IReadOnlyList<IConformanceItem> Items() => WebConformance.Items();

    /// <summary>壊し方に合わせて環境を作り直す（ネットワークやマウントを変える壊し方だけ）。</summary>
    public async Task PrepareAsync(IReadOnlySet<string> breakage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(breakage);
        var lab = _adapter.Lab;
        var needed = breakage.Where(b => ComposeWriter.Breaks.NeedRecreate.Contains(b)).Order(StringComparer.Ordinal).ToList();
        var current = lab.HasState ? lab.State.Breakage.Where(b => ComposeWriter.Breaks.NeedRecreate.Contains(b)).Order(StringComparer.Ordinal).ToList() : null;
        if (current != null && current.SequenceEqual(needed, StringComparer.Ordinal))
        {
            return;
        }

        var build = lab.HasState ? lab.State.BuildKind : "production";
        var profile = lab.HasState ? lab.State.Profile : null;
        _adapter.Log(needed.Count > 0 ? $"壊し方（{string.Join(", ", needed)}）に合わせて環境を作り直します" : "通常の環境に作り直します");
        await lab.UpAsync(new UpOptions(build, needed.ToHashSet(StringComparer.Ordinal), profile, false, false), cancellationToken).ConfigureAwait(false);
    }

    public void Attach(ConformanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Add(_adapter.Lab);
    }
}
