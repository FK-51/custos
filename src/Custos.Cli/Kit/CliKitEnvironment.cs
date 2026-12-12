using System.Text.Json.Nodes;
using Custos.Core.Adapters;
using Custos.Core.Config;
using Custos.Core.Foundations;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Verification.Kit;

namespace Custos.Cli.Kit;

/// <summary>
/// 題材の版ごとに、場所（対象アプリのリポジトリ、検証設定、データの置き場所、真実の記録の置き場所）を作り、
/// app.yaml のアダプタで検証環境を起動する（custos adapter verify）。
/// 置き場所：&lt;キットのデータ&gt;/subjects/&lt;ドライバ&gt;/&lt;題材&gt;/{app,verify,data,truth}/&lt;版&gt;-&lt;ビルド&gt;。
/// </summary>
public sealed class CliKitEnvironment : IKitEnvironment
{
    private readonly string _frameworkRepo;
    private readonly string _kitData;
    private readonly string? _dockerHost;
    private readonly Action<string> _log;

    /// <summary>作る。</summary>
    public CliKitEnvironment(string frameworkRepo, string kitData, string? dockerHost, Action<string> log)
    {
        _frameworkRepo = frameworkRepo;
        _kitData = kitData;
        _dockerHost = dockerHost;
        _log = log;
    }

    /// <summary>題材の置き場所の根（隠しの題材は名前を出さず、版のハッシュにする）。</summary>
    public string SubjectRoot(KitSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return Path.Combine(_kitData, "subjects", subject.Driver, subject.Hidden ? "hidden-" + subject.Version : subject.Name);
    }

    /// <inheritdoc />
    public async Task<KitSession> StartAsync(KitSubject subject, string? hole, string build, IReadOnlyDictionary<string, string> subjectEnvironment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var variant = (hole ?? "no-hole") + "-" + build;
        var root = SubjectRoot(subject);
        var appRepo = await subject.PrepareAppAsync(hole, Path.Combine(root, "app", variant), cancellationToken).ConfigureAwait(false);

        // 検証設定は、題材のものを写して使う（フレームワークのリポジトリの中には置けない。Workspace.CheckSeparation）
        var verifyRepo = Path.Combine(root, "verify", variant);
        if (Directory.Exists(verifyRepo))
        {
            Directory.Delete(verifyRepo, recursive: true);
        }

        CopyDirectory(subject.VerifyDir, verifyRepo);

        // データの置き場所は版ごとに分ける（初期のスナップショットを版の間で使い回さない）
        var dataDir = Path.Combine(root, "data", variant);
        if (Directory.Exists(dataDir))
        {
            Directory.Delete(dataDir, recursive: true);
        }

        Directory.CreateDirectory(dataDir);

        // 真実の記録の置き場所：題材のコンテナにだけマウントする。毎回空から始める
        var truthDir = Path.Combine(root, "truth", variant);
        if (Directory.Exists(truthDir))
        {
            Directory.Delete(truthDir, recursive: true);
        }

        Directory.CreateDirectory(truthDir);
        if (!OperatingSystem.IsWindows())
        {
            // 題材のコンテナの利用者（root でないことがある）が書けるようにする
            File.SetUnixFileMode(truthDir, (UnixFileMode)0b111_111_111);
        }

        var workspace = new Workspace(verifyRepo, dataDir, appRepo, _frameworkRepo);
        workspace.CheckSeparation();
        var config = ConfigLoader.Load(workspace.ConfigDir, ConfigLoader.GeneratedDir(dataDir)).Require();
        var adapter = AdapterCatalog.Create(config.App.Adapter, workspace, config, _dockerHost, _log);
        Run? run = null;
        try
        {
            _log($"  題材の版 {(subject.Hidden ? "（隠し）" : subject.Name)} {(subject.Hidden && hole != null ? "（穴入り）" : hole ?? "穴なし")}／{build} を起動します");
            await adapter.Platform.Foundation.UpAsync(new FoundationUp(build, false, null, new KitSubjectMount(truthDir, subject.ControlPort, subjectEnvironment)), cancellationToken).ConfigureAwait(false);
            run = new RunStore(workspace.ResultsDir).Begin("adapter-kit", config.Hash, config.FileHashes, new Dictionary<string, string>(StringComparer.Ordinal) { ["variant"] = variant });
        }
        catch
        {
            await StopAsync(adapter, null, workspace.BuildDir).ConfigureAwait(false);
            throw;
        }

        var started = run;
        return new KitSession(subject, hole, build, adapter.Platform, Path.Combine(truthDir, "truth.jsonl"), started, () => StopAsync(adapter, started, workspace.BuildDir));
    }

    private async ValueTask StopAsync(IPlatformAdapter adapter, Run? run, string? buildDir = null)
    {
        try
        {
            run?.Seal("completed");
        }
        catch (IOException e)
        {
            _log("  結果の封ができませんでした：" + e.Message);
        }

        try
        {
            await adapter.Environment.DownAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CustosException or IOException or TimeoutException)
        {
            _log("  検証環境の片付けに失敗しました：" + e.Message);
        }

        await adapter.DisposeAsync().ConfigureAwait(false);

        // イメージを作る作業場所（部品の発行の出力など）は、イメージができた後は要らない。版の数だけ残すとディスクを使い切る（2026-12-12 に手元の機械が満杯になった）
        if (buildDir != null && Directory.Exists(buildDir))
        {
            try
            {
                Directory.Delete(buildDir, recursive: true);
            }
            catch (IOException e)
            {
                _log("  イメージの作業場所を消せませんでした：" + e.Message);
            }
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? destination);
            File.Copy(file, target, overwrite: true);
        }
    }
}

/// <summary>キットの置き場所と、結果の記録。</summary>
public static class KitPlaces
{
    /// <summary>隠しの題材と隠しの変異の置き場所を指す環境変数。</summary>
    public const string HiddenVariable = "CUSTOS_KIT_HIDDEN";

    /// <summary>フレームワークのリポジトリ。</summary>
    public static string FrameworkRepo(CliArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Path.GetFullPath(args.Get("framework-repo") ?? Environment.GetEnvironmentVariable("CUSTOS_FRAMEWORK_REPO") ?? Workspace.FindFrameworkRepo());
    }

    /// <summary>キットのデータの置き場所（&lt;データの置き場所&gt;/kit）。Docker の VM から見える場所にする。</summary>
    public static string DataDir(CliArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var data = args.Get("data-dir") ?? Environment.GetEnvironmentVariable("CUSTOS_DATA_DIR")
            ?? throw new CustosException("キットのデータの置き場所が分かりません。--data-dir か環境変数 CUSTOS_DATA_DIR で指定してください（Docker の VM から見える場所）");
        return Path.Combine(Path.GetFullPath(data), "kit");
    }

    /// <summary>隠しの題材の置き場所（なければ null）。</summary>
    public static string? HiddenRoot(CliArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var value = args.Get("hidden-dir") ?? Environment.GetEnvironmentVariable(HiddenVariable);
        return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
    }

    /// <summary>題材を選ぶ（set：visible、hidden、all。subject：名前で絞る）。</summary>
    public static IReadOnlyList<KitSubject> Subjects(string frameworkRepo, string? hiddenRoot, string driver, string set, string? subject)
    {
        var list = new List<KitSubject>();
        if (set is "visible" or "all")
        {
            list.AddRange(KitSubject.Discover(Path.Combine(frameworkRepo, "kit", "visible"), driver, hidden: false));
        }

        if (set is "hidden" or "all")
        {
            if (hiddenRoot == null || !Directory.Exists(hiddenRoot))
            {
                throw new CustosException($"隠しの題材の置き場所がありません（環境変数 {HiddenVariable} か --hidden-dir。人間が用意する非公開のリポジトリ）");
            }

            if (Workspace.IsInside(hiddenRoot, frameworkRepo))
            {
                throw new CustosException("隠しの題材を、フレームワークのリポジトリ（公開）の中に置かないでください：" + hiddenRoot);
            }

            list.AddRange(KitSubject.Discover(hiddenRoot, driver, hidden: true));
        }

        if (subject != null)
        {
            list = list.Where(s => s.Name == subject).ToList();
        }

        return list;
    }

    /// <summary>キットの版（キットの文書、題材、検査のコードのハッシュ）。</summary>
    public static string KitVersion(string frameworkRepo) => Hashing.Sha256Hex(string.Join("\n",
        KitHashes.Directory(Path.Combine(frameworkRepo, "kit", "spec")),
        KitHashes.Directory(Path.Combine(frameworkRepo, "kit", "visible")),
        KitHashes.Directory(Path.Combine(frameworkRepo, "kit", "mutants")),
        KitHashes.Directory(Path.Combine(frameworkRepo, "src", "Custos.Verification", "Kit"))))[..16];

    /// <summary>ドライバの版（ドライバのディレクトリのハッシュ）。</summary>
    public static string DriverVersion(string frameworkRepo, string driver) => KitHashes.Directory(Path.Combine(frameworkRepo, "drivers", driver));

    /// <summary>フレームワークのコミット（と、手元の変更があるか）。</summary>
    public static async Task<(string Commit, bool Dirty)> FrameworkCommitAsync(string frameworkRepo, CancellationToken cancellationToken)
    {
        var head = await ProcessRunner.RunAsync("git", ["-C", frameworkRepo, "rev-parse", "HEAD"], timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        var status = await ProcessRunner.RunAsync("git", ["-C", frameworkRepo, "status", "--porcelain"], timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        return (head.ExitCode == 0 ? head.StandardOutput.Trim() : "unknown", status.ExitCode != 0 || status.StandardOutput.Trim().Length > 0);
    }

    /// <summary>結果の記録の置き場所。</summary>
    public static string RecordsDir(string kitData) => Path.Combine(kitData, "records");

    /// <summary>記録に、中身のハッシュ（result_hash）を付けて保存する。</summary>
    public static string SaveRecord(string kitData, string kind, JsonObject record)
    {
        ArgumentNullException.ThrowIfNull(record);
        record.Remove("result_hash");
        var hash = Hashing.Sha256Hex(Custos.Core.Facts.FactJson.Canonical(record));
        record["result_hash"] = hash;
        var dir = RecordsDir(kitData);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{kind}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{hash[..8]}.json");
        File.WriteAllText(path, record.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return path;
    }

    /// <summary>記録の中身のハッシュが合っているか。</summary>
    public static bool RecordIntact(JsonObject record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var copy = (JsonObject)record.DeepClone();
        var claimed = copy["result_hash"]?.ToString();
        copy.Remove("result_hash");
        return claimed != null && claimed == Hashing.Sha256Hex(Custos.Core.Facts.FactJson.Canonical(copy));
    }
}
