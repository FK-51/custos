using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>
/// 別の場所（検証用リポジトリ、アプリ、データの置き場所）を指定して、custos のコマンドを子のプロセスで実行する。
/// custos init と custos selftest が、作ったばかりの検証用リポジトリで up や conformance を回すのに使う。
/// </summary>
public sealed class SubCustos
{
    private readonly Dictionary<string, string?> _environment;
    private readonly string _dotnet;
    private readonly string _dll;

    /// <summary>作る。</summary>
    public SubCustos(string verifyRepo, string appRepo, string dataDir, string frameworkRepo, string? readonlyRepos = null)
    {
        _environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["CUSTOS_VERIFY_REPO"] = verifyRepo,
            ["CUSTOS_APP_REPO"] = appRepo,
            ["CUSTOS_DATA_DIR"] = dataDir,
            ["CUSTOS_FRAMEWORK_REPO"] = frameworkRepo,
            ["CUSTOS_READONLY_REPOS"] = readonlyRepos ?? Environment.GetEnvironmentVariable("CUSTOS_READONLY_REPOS"),
        };
        _dotnet = Environment.ProcessPath ?? "dotnet";
        _dll = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? throw new CustosException("custos の場所がわかりません");
    }

    /// <summary>子のプロセスの環境変数。</summary>
    public IReadOnlyDictionary<string, string?> Variables => _environment;

    /// <summary>実行する。標準エラー出力の終わりを、進み具合として出す。</summary>
    public async Task<ProcessResult> RunAsync(string label, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        CliContext.Log($"{label}: custos {string.Join(' ', arguments)}");
        var dotnetArgs = _dotnet.EndsWith("dotnet", StringComparison.Ordinal) || _dotnet.EndsWith("dotnet.exe", StringComparison.Ordinal) ? (IEnumerable<string>)[_dll, .. arguments] : arguments;
        var result = await ProcessRunner.RunAsync(_dotnet, dotnetArgs, _environment, null, null, timeout, cancellationToken).ConfigureAwait(false);
        var tail = result.StandardError.Length > 2000 ? result.StandardError[^2000..] : result.StandardError;
        if (tail.Length > 0)
        {
            CliContext.Log(tail.TrimEnd());
        }

        return result;
    }

    /// <summary>実行し、失敗なら例外にする。</summary>
    public async Task<ProcessResult> RunCheckedAsync(string label, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var result = await RunAsync(label, arguments, timeout, cancellationToken).ConfigureAwait(false);
        result.EnsureSuccess("custos " + string.Join(' ', arguments));
        return result;
    }

    /// <summary>結果の保存先で、種類（例：conformance）の最新の実行のディレクトリ。</summary>
    public static string? LatestRun(string dataDir, string kind)
    {
        var runs = Path.Combine(dataDir, "results", "runs");
        return Directory.Exists(runs) ? Directory.GetDirectories(runs, "*-" + kind).OrderDescending(StringComparer.Ordinal).FirstOrDefault() : null;
    }
}
