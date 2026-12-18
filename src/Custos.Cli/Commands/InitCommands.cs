using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Onboarding;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>
/// custos init（設計書 第24.9節、作業指示書 タスク4）：アプリのリポジトリを読み、配管の層を埋めた最小の検証用リポジトリを作る。
/// 検出した値で環境を起動し、適合テストの A、B、C、E を判定器にして、通るまで候補の値を試す。
/// アプリのリポジトリは読むだけ。検証用リポジトリの既存のファイルは上書きしない。
/// </summary>
public static class InitCommands
{
    /// <summary>試す値の順番（候補が複数ある値）。</summary>
    private static readonly string[] TryOrder = ["app.port", "app.socketio_path", "app.data_dir", "app.db_file", "app.health_path"];

    /// <summary>custos init --app &lt;app-repo&gt; &lt;verify-dir&gt; [--data-dir &lt;dir&gt;] [--no-ai] [--no-up] [--keep-up]。</summary>
    public static async Task<int> InitAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var app = Path.GetFullPath(args.Get("app") ?? throw new CustosException("アプリのリポジトリを --app で指定してください"));
        var verify = Path.GetFullPath(args.Arg(0, "作る検証用リポジトリのディレクトリ"));
        if (!Directory.Exists(app))
        {
            throw new CustosException("アプリのリポジトリがありません：" + app);
        }

        if (File.Exists(Path.Combine(verify, "config", "app.yaml")) || File.Exists(Path.Combine(verify, "config", "environment.yaml")))
        {
            throw new CustosException($"既に検証用リポジトリがあります（{verify}/config）。init は既存の設定を上書きしません。別のディレクトリを指定してください");
        }

        var data = Path.GetFullPath(args.Get("data-dir") ?? Environment.GetEnvironmentVariable("CUSTOS_DATA_DIR") ?? verify.TrimEnd(Path.DirectorySeparatorChar) + "-data");
        var framework = Environment.GetEnvironmentVariable("CUSTOS_FRAMEWORK_REPO") ?? FindFramework();
        foreach (var (a, b) in new[] { (verify, app), (data, app), (data, verify) })
        {
            if (Inside(a, b) || Inside(b, a))
            {
                throw new CustosException($"アプリのリポジトリ、検証用リポジトリ、データの置き場所は、互いの外に置いてください（{a} と {b}）");
            }
        }

        // 1. 検出（読むだけ）
        CliContext.Log("アプリのリポジトリを読んでいます：" + app);
        var result = PlumbingDetector.Detect(app);
        var pins = await PinImagesAsync(result.UnpinnedImages, cancellationToken).ConfigureAwait(false);

        // 2. 最小のひな形
        Directory.CreateDirectory(Path.Combine(verify, "config"));
        var name = result.Get("project")?.Value ?? "app";
        Write(Path.Combine(verify, "config", "app.yaml"), InitWriter.AppYaml(name));
        var environmentPath = Path.Combine(verify, "config", "environment.yaml");
        Write(environmentPath, InitWriter.EnvironmentYaml(result, pins));
        var template = Path.Combine(framework, "templates", "web-socketio", "environment", "testbuild", "Dockerfile");
        if (File.Exists(template))
        {
            Write(Path.Combine(verify, "environment", "testbuild", "Dockerfile"), File.ReadAllText(template));
            Write(Path.Combine(verify, "environment", "testbuild", "activation.json"), InitWriter.ActivationJson(result));
        }

        foreach (var dir in new[] { "scenarios", "registry", "seeds", "hidden-scenarios", "keys", "reference-model", "docs", "drafts" })
        {
            Directory.CreateDirectory(Path.Combine(verify, dir));
        }

        Write(Path.Combine(verify, ".custos-repo-id"), "custos-verify-repo:" + Guid.NewGuid().ToString("N") + "\n");
        Write(Path.Combine(verify, "drafts", "external-deps.md"), InitWriter.ExternalDepsMarkdown(result));

        var summary = new StringBuilder();
        summary.AppendLine(CultureInfo.InvariantCulture, $"# custos init（{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC）");
        summary.AppendLine();
        summary.AppendLine(CultureInfo.InvariantCulture, $"- アプリのリポジトリ：{app}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"- 検証用リポジトリ：{verify}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"- データの置き場所：{data}");
        summary.AppendLine();
        summary.AppendLine("| 値 | 検出した値 | 確かさ | 根拠 |");
        summary.AppendLine("|---|---|---|---|");
        foreach (var value in result.Values.Values.OrderBy(v => v.Key, StringComparer.Ordinal))
        {
            summary.AppendLine(CultureInfo.InvariantCulture, $"| {value.Key} | `{value.Value}` | {Certainty.Text(value.Certainty)}{(value.Unconfirmed ? "（未確認）" : string.Empty)} | {value.Evidence} |");
        }

        foreach (var note in result.Notes)
        {
            summary.AppendLine();
            summary.AppendLine("- " + note);
        }

        summary.AppendLine();
        summary.AppendLine(CultureInfo.InvariantCulture, $"外部サービスへの依存の候補：{result.External.Count} 件（drafts/external-deps.md）");
        CliContext.Out(summary.ToString());

        if (args.Flag("no-up"))
        {
            CliContext.Out("--no-up：環境の起動と適合テストはしていません。custos up と custos conformance --stage 0 で確かめてください");
            return 0;
        }

        // 3. 起動して、適合テストの A、B、C、E を判定器にする。通らなければ、候補が複数ある値を順に試す
        var sub = new SubCustos(verify, app, data, framework, string.Join(':', new[] { app, Environment.GetEnvironmentVariable("CUSTOS_READONLY_REPOS") }.Where(s => !string.IsNullOrEmpty(s))));
        var attemptsPath = Path.Combine(data, "onboarding", "init-attempts.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(attemptsPath) ?? data);
        var attempt = 0;
        var (passed, failed) = await TryAsync(sub, data, cancellationToken).ConfigureAwait(false);
        Record(attemptsPath, ++attempt, [], passed, failed);
        foreach (var key in TryOrder)
        {
            if (passed || result.Get(key) is not { Candidates.Count: > 1 } detected)
            {
                continue;
            }

            foreach (var candidate in detected.Candidates.Skip(1))
            {
                var original = File.ReadAllText(environmentPath);
                File.WriteAllText(environmentPath, InitWriter.Replace(original, key, candidate));
                CliContext.Log($"init：{key} を {candidate} にして試します");
                var (ok, failures) = await TryAsync(sub, data, cancellationToken).ConfigureAwait(false);
                Record(attemptsPath, ++attempt, [(key, candidate)], ok, failures);
                if (ok || failures.Count < failed.Count)
                {
                    // 良くなった値は残す（ほかの値と組み合わせて試す）
                    passed = ok;
                    failed = failures;
                    if (ok)
                    {
                        break;
                    }
                }
                else
                {
                    File.WriteAllText(environmentPath, original);
                }
            }
        }

        if (!args.Flag("keep-up") && !passed)
        {
            await sub.RunAsync("init", ["down"], TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        }

        if (passed)
        {
            CliContext.Out($"段階0の適合テスト（A、B、C、E の必須項目）に合格しました（{attempt} 回目）。試した値：{attemptsPath}");
            CliContext.Out("次は custos config check で「未確認」の値を確かめ、custos observe で通信を記録してください（設計書 第24.10節）。");
            return 0;
        }

        CliContext.Out($"段階0の適合テストに合格しませんでした（{attempt} 通りを試しました。失敗した項目：{string.Join(", ", failed)}）。試した値：{attemptsPath}");
        if (!args.Flag("no-ai"))
        {
            CliContext.Out("設定作成役に直させるには：custos config-author plumbing（失敗の内容とアプリのコードを渡し、直した値を下書きにします）");
        }

        return 1;
    }

    private static async Task<(bool Passed, IReadOnlyList<string> Failed)> TryAsync(SubCustos sub, string data, CancellationToken cancellationToken)
    {
        var up = await sub.RunAsync("init", ["up"], TimeSpan.FromMinutes(60), cancellationToken).ConfigureAwait(false);
        if (!up.Succeeded)
        {
            return (false, ["up"]);
        }

        await sub.RunAsync("init", ["conformance", "--stage", "0"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
        var run = SubCustos.LatestRun(data, "conformance");
        if (run == null || !File.Exists(Path.Combine(run, "conformance.json")))
        {
            return (false, ["conformance"]);
        }

        var report = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(run, "conformance.json"), cancellationToken).ConfigureAwait(false));
        var required = (report?["items"] as JsonArray ?? []).OfType<JsonObject>().Where(i => i["kind"]?.ToString() == "required").Select(i => i["id"]?.ToString()).ToHashSet(StringComparer.Ordinal);
        var failed = (report?["results"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(r => required.Contains(r["id"]?.ToString()) && r["verdict"]?.ToString() is "fail" or "error")
            .Select(r => r["id"]?.ToString() ?? "?").ToList();
        var passed = report?["required_all_passed"]?.GetValue<bool>() ?? failed.Count == 0;
        return (passed, failed);
    }

    private static void Record(string path, int attempt, IReadOnlyList<(string Key, string Value)> changes, bool passed, IReadOnlyList<string> failed)
    {
        var line = new JsonObject
        {
            ["attempt"] = attempt,
            ["at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["changes"] = new JsonArray(changes.Select(c => (JsonNode?)new JsonObject { ["key"] = c.Key, ["value"] = c.Value }).ToArray()),
            ["passed"] = passed,
            ["failed"] = new JsonArray(failed.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
        };
        File.AppendAllText(path, line.ToJsonString() + "\n");
    }

    /// <summary>Dockerfile の FROM のイメージを、ダイジェストで固定する（docker pull して RepoDigests を読む。ビルドの時の取得なので外部へ通信してよい）。</summary>
    private static async Task<Dictionary<string, string>> PinImagesAsync(IReadOnlyList<string> images, CancellationToken cancellationToken)
    {
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        if (images.Count == 0)
        {
            return pins;
        }

        var env = new Dictionary<string, string?>(StringComparer.Ordinal) { ["DOCKER_HOST"] = DockerHost() };
        foreach (var image in images)
        {
            var pull = await ProcessRunner.RunAsync("docker", ["pull", "--quiet", image], env, timeout: TimeSpan.FromMinutes(20), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!pull.Succeeded)
            {
                CliContext.Log($"土台のイメージ {image} を取得できませんでした（ダイジェストは未確認のまま）：{pull.StandardError.Trim()}");
                continue;
            }

            var inspect = await ProcessRunner.RunAsync("docker", ["image", "inspect", "--format", "{{json .RepoDigests}}", image], env, timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false);
            var digest = (JsonNode.Parse(inspect.StandardOutput.Trim()) as JsonArray ?? []).Select(n => n?.ToString()).OfType<string>().FirstOrDefault(d => d.Contains("@sha256:", StringComparison.Ordinal));
            if (digest != null)
            {
                pins[image] = digest[(digest.IndexOf('@') + 1)..];
            }
        }

        return pins;
    }

    private static string? DockerHost()
    {
        var env = Environment.GetEnvironmentVariable("DOCKER_HOST");
        if (!string.IsNullOrEmpty(env))
        {
            return env;
        }

        var colima = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".colima", "custos", "docker.sock");
        return File.Exists(colima) ? "unix://" + colima : null;
    }

    private static void Write(string path, string text)
    {
        if (File.Exists(path))
        {
            CliContext.Log("既にあるので書きません：" + path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllText(path, text);
    }

    private static bool Inside(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private static string FindFramework()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Custos.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? AppContext.BaseDirectory;
    }
}
