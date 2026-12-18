using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Results;
using Custos.Core.Util;

namespace Custos.Cli;

/// <summary>コマンドの実行に必要なもの（場所、設定、プラットフォームアダプタ、結果の保存先）。</summary>
public sealed class CliContext : IAsyncDisposable
{
    private readonly CliArgs _args;
    private Workspace? _workspace;
    private ConfigLoadResult? _config;
    private IPlatformAdapter? _adapter;

    /// <summary>作る。</summary>
    public CliContext(CliArgs args)
    {
        _args = args;
    }

    /// <summary>場所。</summary>
    public Workspace Workspace => _workspace ??= Workspace.Resolve(_args.Get("verify-repo"), _args.Get("data-dir"), _args.Get("app-repo"), _args.Get("framework-repo"));

    /// <summary>設定の読み込みの結果（誤りを含む）。</summary>
    public ConfigLoadResult ConfigResult => _config ??= ConfigLoader.Load(_args.Get("config-dir") ?? Workspace.ConfigDir, ConfigLoader.GeneratedDir(Workspace.DataDir));

    /// <summary>誤りのない設定。誤りがあれば例外。</summary>
    public ConfigSet Config => ConfigResult.Require();

    /// <summary>プラットフォームアダプタ（app.yaml の adapter で選ぶ。初めて使うときに作る）。</summary>
    public IPlatformAdapter Adapter => _adapter ??= AdapterCatalog.Create(Config.App.Adapter, Workspace, Config, _args.Get("docker-host"), Log);

    /// <summary>検証環境。</summary>
    public IVerificationEnvironment Environment => Adapter.Environment;

    /// <summary>起動中の検証環境。起動していなければ例外。</summary>
    public EnvironmentInfo Running => Environment.Current ?? throw new CustosException("検証環境が起動していません。custos up を先に実行してください");

    /// <summary>適合テスト。</summary>
    public IConformanceSuite Conformance => new Custos.Verification.Conformance.PlatformConformance(Adapter.Platform);

    /// <summary>段階1の機械判定。アダプタが対応していなければ例外。</summary>
    public IMachineJudging Judging => Adapter.Judging ?? throw Unsupported("段階1の機械判定");

    /// <summary>段階2の再現性。アダプタが対応していなければ例外。</summary>
    public IReproduction Reproduction => Adapter.Reproduction ?? throw Unsupported("段階2の再現性");

    /// <summary>段階3の AI の役。アダプタが対応していなければ例外。</summary>
    public IAgentRoles Agents => Adapter.Agents ?? throw Unsupported("段階3の AI の役");

    /// <summary>段階4の校正。アダプタが対応していなければ例外。</summary>
    public ICalibration Calibration => Adapter.Calibration ?? throw Unsupported("段階4の校正");

    /// <summary>最初の繋ぎ込み（観測、下書きの材料）。アダプタが対応していなければ例外。</summary>
    public IOnboarding Onboarding => Adapter.Onboarding ?? throw Unsupported("最初の繋ぎ込み（観測と下書き）");

    /// <summary>段階5の性能。アダプタが対応していなければ例外。</summary>
    public IPerformance Performance => Adapter.Performance ?? throw Unsupported("段階5の性能");

    /// <summary>結果の保存先。</summary>
    public RunStore Results => new(Workspace.ResultsDir);

    /// <summary>JSON で出すか。</summary>
    public bool JsonOutput => _args.Flag("json");

    /// <summary>進み具合を標準エラー出力に書く。</summary>
    public static void Log(string message) => Console.Error.WriteLine(message);

    /// <summary>結果を標準出力に書く。</summary>
    public static void Out(string text) => Console.Out.WriteLine(text);

    /// <summary>JSON を整形して標準出力に書く。</summary>
    public static void OutJson(JsonNode? node) =>
        Console.Out.WriteLine(node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null");

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_adapter != null)
        {
            await _adapter.DisposeAsync().ConfigureAwait(false);
        }
    }

    private CustosException Unsupported(string capability) => new($"アダプタ {Adapter.Name} は{capability}に対応していません（app.yaml の adapter）");
}
