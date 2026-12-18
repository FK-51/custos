using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Cli.Kit;
using Custos.Core.Agents;
using Custos.Core.Util;
using Custos.Verification.Agents;
using Custos.Verification.Kit;

namespace Custos.Cli.Commands;

/// <summary>custos adapter roles / sandbox-check / author / accept：適合キットの作成役と、ドライバの取り込み（作業指示書 タスク9、タスク11）。</summary>
public static class AdapterAuthorCommands
{
    /// <summary>作成役のサンドボックスが出てよい宛先（モデルの API）。</summary>
    private static readonly string[] ModelApiHosts = ["api.anthropic.com", "statsig.anthropic.com", "api.openai.com", "chatgpt.com", "generativelanguage.googleapis.com", "oauth2.googleapis.com"];

    /// <summary>custos adapter roles：作成役の割り当てと制約（kit/agents.yaml）を表示する。</summary>
    public static Task<int> RolesAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var framework = KitPlaces.FrameworkRepo(args);
        var config = KitRoles.Load(framework);
        foreach (var role in new[] { KitRoles.AdapterAuthor, KitRoles.KitAuthor })
        {
            var assigned = AgentSelection.Configured(config, role);
            CliContext.Out($"{role}：{assigned.Label}");
        }

        CliContext.Out($"制約：{string.Join("、", config.Differ.Select(g => "differ [" + string.Join(", ", g) + "]"))}（違反なし）");
        return Task.FromResult(0);
    }

    /// <summary>
    /// custos adapter sandbox-check：作成役のサンドボックスを立て、隠しの題材、隠しの変異、キット、フレームワーク、検証設定に触れられないこと、
    /// 作業場所に指示のファイルがないこと、出口がモデルの API の外に出られないことを確かめる（タスク9 の完了の確認）。
    /// </summary>
    public static async Task<int> SandboxCheckAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var driver = args.Get("driver") ?? throw new CustosException("--driver を指定してください");
        var role = args.Get("role") ?? KitRoles.AdapterAuthor;
        var framework = KitPlaces.FrameworkRepo(args);
        var kitData = KitPlaces.DataDir(args);
        var hidden = KitPlaces.HiddenRoot(args);
        var config = KitRoles.Load(framework);
        var root = Path.Combine(kitData, "authoring", driver, role);
        var work = Path.Combine(root, "workspace");
        if (role == KitRoles.AdapterAuthor)
        {
            AuthoringWorkspace.PrepareAdapterAuthor(framework, driver, work, fromScratch: false, LatestVisibleRecords(kitData, driver));
        }
        else if (role == KitRoles.KitAuthor)
        {
            AuthoringWorkspace.PrepareKitAuthor(framework, driver, work);
        }
        else
        {
            throw new CustosException($"--role は {KitRoles.AdapterAuthor} か {KitRoles.KitAuthor} にしてください");
        }

        var problems = new JsonArray();
        // 題材作成役は、ドライバのコードを見ない
        if (role == KitRoles.KitAuthor)
        {
            var driverDir = Path.Combine(framework, "drivers", driver);
            var driverFiles = Directory.EnumerateFiles(driverDir, "*", SearchOption.AllDirectories).Where(f => !f.Contains("/node_modules/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal))
                .Select(f => Hashing.Sha256Hex(File.ReadAllBytes(f))).ToHashSet(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories))
            {
                if (driverFiles.Contains(Hashing.Sha256Hex(File.ReadAllBytes(file))))
                {
                    problems.Add("題材作成役の作業場所に、ドライバのファイルがあります：" + Path.GetRelativePath(work, file));
                }
            }
        }

        var assigned = AgentSelection.Configured(config, role);
        await using var sandbox = AdapterCatalog.CreateAuthoringSandbox(framework, work, Path.Combine(root, "state"), "custos-author-" + role.Replace('_', '-'), [assigned.Agent], ModelApiHosts, args.Get("docker-host"), CliContext.Log);
        await sandbox.StartAsync(cancellationToken).ConfigureAwait(false);
        var protectedRoots = new List<string> { Path.Combine(framework, "kit"), framework, KitPlaces.RecordsDir(kitData) };
        if (hidden != null)
        {
            protectedRoots.Add(hidden);
        }

        // ホストの場所がそのまま見えていないか（/mnt や /home はイメージに元からある空のディレクトリなので試さない。マウントは上で全部見ている）
        var hostHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var check = await sandbox.IsolationCheckAsync(protectedRoots, [hostHome, "/var/run/docker.sock", "/run/docker.sock"], cancellationToken).ConfigureAwait(false);
        foreach (var problem in problems)
        {
            (check["problems"] as JsonArray)?.Add(problem?.DeepClone());
        }

        var ok = (check["problems"] as JsonArray ?? []).Count == 0;
        check["ok"] = ok;
        check["role"] = role;
        check["agent"] = assigned.Label;
        if (context.JsonOutput)
        {
            CliContext.OutJson(check);
        }
        else
        {
            CliContext.Out($"# 作成役のサンドボックスの隔離（{role}、{assigned.Label}）");
            CliContext.Out("マウント：" + string.Join("、", (check["mounts"] as JsonArray ?? []).Select(m => m?.ToString())));
            CliContext.Out("許した宛先の外への出口：" + check["outside_egress"]);
            foreach (var problem in check["problems"] as JsonArray ?? [])
            {
                CliContext.Out("- " + problem);
            }

            CliContext.Out(ok ? "隔離の確認：合格" : "隔離の確認：不合格");
        }

        return ok ? 0 : 1;
    }

    /// <summary>
    /// custos adapter author：アダプタ作成役に、ドライバを書かせる（タスク11）。回ごとに、役がサンドボックスの作業場所でドライバを書き、
    /// フレームワークがそれをフレームワークの複製（git worktree）に入れてビルドし、見える題材だけでキットを回して、結果を次の回の役に渡す。
    /// --agent を省くと代役（scripted：何も変えない。手順の確かめ用）。AI は明示したときだけ動かす（費用と、モデルの API への送信があるため）。
    /// </summary>
    public static async Task<int> AuthorAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var driver = args.Get("driver") ?? throw new CustosException("--driver を指定してください");
        var framework = KitPlaces.FrameworkRepo(args);
        var kitData = KitPlaces.DataDir(args);
        var config = KitRoles.Load(framework);
        var agent = AgentSelection.Resolve(config, KitRoles.AdapterAuthor, args.Get("agent"));
        var rounds = (int)args.Number("rounds", 3);
        var fromScratch = args.Flag("from-scratch");
        var trials = (int)args.Number("trials", 3);
        var root = Path.Combine(kitData, "authoring", driver, KitRoles.AdapterAuthor);
        var work = Path.Combine(root, "workspace");
        var candidateData = Path.Combine(root, "candidate-data");
        AuthoringWorkspace.PrepareAdapterAuthor(framework, driver, work, fromScratch, LatestVisibleRecords(kitData, driver));
        var worktree = await PrepareWorktreeAsync(framework, Path.Combine(root, "worktree"), cancellationToken).ConfigureAwait(false);
        var log = new JsonArray();
        var passed = false;
        await using var sandbox = agent.IsScripted ? null : AdapterCatalog.CreateAuthoringSandbox(framework, work, Path.Combine(root, "state"), "custos-author-adapter", [agent.Agent], ModelApiHosts, args.Get("docker-host"), CliContext.Log);
        if (sandbox != null)
        {
            await sandbox.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var round = 1; round <= rounds && !passed; round++)
        {
            CliContext.Log($"== 作成の {round} 回目（{agent.Label}）");
            var entry = new JsonObject { ["round"] = round };
            if (sandbox != null)
            {
                var launcher = AgentLaunchers.Create(sandbox, config, agent.Agent);
                var transcript = Path.Combine(root, "transcripts", $"round-{round.ToString("D2", CultureInfo.InvariantCulture)}.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(transcript) ?? root);
                var result = await launcher.RunAsync(new AgentRunRequest(KitRoles.AdapterAuthor, agent.Model, AuthorSystemPrompt(driver), AgentTools.Change, null, AuthorPrompt(driver, round, fromScratch), transcript), cancellationToken).ConfigureAwait(false);
                entry["agent_ok"] = result.Ok;
                entry["agent_error"] = result.Error;
                entry["cost_usd"] = result.Cost.Usd;
                entry["transcript"] = transcript;
            }
            else
            {
                entry["agent_ok"] = true;
                entry["agent_error"] = "代役（scripted）：作業場所を変えない";
            }

            // 役のドライバを、フレームワークの複製に入れてビルドし、見える題材だけでキットを回す
            var candidateDriver = Path.Combine(worktree, "drivers", driver);
            if (Directory.Exists(candidateDriver))
            {
                Directory.Delete(candidateDriver, recursive: true);
            }

            CopyTree(Path.Combine(work, "driver"), candidateDriver);
            var build = await ProcessRunner.RunAsync(DotnetExecutable(), ["build", Path.Combine(worktree, "src", "Custos.Cli", "Custos.Cli.csproj"), "--artifacts-path", Path.Combine(worktree, "artifacts"), "-v", "q", "-nologo"], BuildEnvironment(), worktree, null, TimeSpan.FromMinutes(20), cancellationToken).ConfigureAwait(false);
            var feedback = Path.Combine(work, "feedback");
            Directory.CreateDirectory(feedback);
            if (!build.Succeeded)
            {
                var errors = string.Join("\n", (build.StandardOutput + "\n" + build.StandardError).Split('\n').Where(l => l.Contains("error", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Take(200));
                File.WriteAllText(Path.Combine(feedback, "build.txt"), errors);
                entry["build"] = "failed";
                entry["build_errors"] = errors.Length > 4000 ? errors[..4000] : errors;
                log.Add(entry);
                CliContext.Log("   ビルドに失敗しました（誤りを役に返します）");
                continue;
            }

            File.WriteAllText(Path.Combine(feedback, "build.txt"), "ビルドに成功しました\n");
            entry["build"] = "ok";
            var verify = await ProcessRunner.RunAsync(DotnetExecutable(), [Path.Combine(worktree, "artifacts", "bin", "Custos.Cli", "debug", "custos.dll"), "adapter", "verify", "--driver", driver, "--set", "visible", "--trials", trials.ToString(CultureInfo.InvariantCulture), "--data-dir", candidateData, "--framework-repo", worktree, "--json"], BuildEnvironment(), worktree, null, TimeSpan.FromHours(3), cancellationToken).ConfigureAwait(false);
            var record = Directory.Exists(KitPlaces.RecordsDir(Path.Combine(candidateData, "kit")))
                ? Directory.GetFiles(KitPlaces.RecordsDir(Path.Combine(candidateData, "kit")), "verify-*.json").OrderBy(f => f, StringComparer.Ordinal).LastOrDefault()
                : null;
            if (record != null)
            {
                File.Copy(record, Path.Combine(work, "results", Path.GetFileName(record)), overwrite: true);
                var node = JsonNode.Parse(File.ReadAllText(record)) as JsonObject;
                passed = node?["passed"]?.GetValue<bool>() == true;
                entry["kit_record"] = record;
                entry["kit_passed"] = passed;
                entry["kit_failed_checks"] = new JsonArray((node?["results"] as JsonArray ?? []).OfType<JsonObject>().Where(r => r["outcome"]?.ToString() == KitCheckResult.Failed).Select(r => (JsonNode?)JsonValue.Create($"{r["check"]}（{r["variant"]}）")).ToArray());
            }
            else
            {
                entry["kit_passed"] = false;
                entry["kit_error"] = (verify.StandardError.Length > 4000 ? verify.StandardError[^4000..] : verify.StandardError).Trim();
                File.WriteAllText(Path.Combine(feedback, "kit.txt"), verify.StandardError);
            }

            log.Add(entry);
            CliContext.Log($"   キット（見える題材）：{(passed ? "合格" : "不合格")}");
        }

        var summary = new JsonObject
        {
            ["kind"] = "adapter-author",
            ["driver"] = driver,
            ["agent"] = agent.Label,
            ["from_scratch"] = fromScratch,
            ["passed_visible"] = passed,
            ["rounds"] = log,
        };
        var path = KitPlaces.SaveRecord(kitData, "author", summary);
        CliContext.Out($"アダプタ作成役（{agent.Label}）：{log.Count} 回で、見える題材のキットに{(passed ? "合格" : "合格せず")}。記録：{path}");
        CliContext.Out($"役の作業場所：{work}（ドライバは driver/、キットの結果は results/、ビルドの誤りは feedback/）");
        return passed ? 0 : 1;
    }

    /// <summary>
    /// custos adapter accept：ドライバを取り込む前に、キットの --set all の合格の記録（試行 100 回以上、全検査、手元の変更なし）が、
    /// いまのドライバとキットの版にあることを確かめ、取り込みの記録を kit/accepted/&lt;ドライバ&gt;.json に残す（タスク9 の5）。
    /// </summary>
    public static Task<int> AcceptAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var driver = args.Get("driver") ?? throw new CustosException("--driver を指定してください");
        var framework = KitPlaces.FrameworkRepo(args);
        var kitData = KitPlaces.DataDir(args);
        var driverVersion = KitPlaces.DriverVersion(framework, driver);
        var kitVersion = KitPlaces.KitVersion(framework);
        var reasons = new List<string>();
        JsonObject? accepted = null;
        string? acceptedPath = null;
        IEnumerable<string> paths = Directory.Exists(KitPlaces.RecordsDir(kitData)) ? Directory.GetFiles(KitPlaces.RecordsDir(kitData), "verify-*.json").OrderByDescending(f => f, StringComparer.Ordinal) : [];
        foreach (var path in paths)
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject record || record["driver"]?.ToString() != driver)
            {
                continue;
            }

            var why = AcceptanceProblems(record, driverVersion, kitVersion);
            if (why.Count == 0)
            {
                accepted = record;
                acceptedPath = path;
                break;
            }

            reasons.Add($"{Path.GetFileName(path)}：{string.Join("、", why)}");
        }

        if (accepted == null)
        {
            CliContext.Out($"取り込めません：ドライバ {driver}（版 {driverVersion}）とキット（版 {kitVersion}）の、--set all の合格の記録がありません。");
            foreach (var reason in reasons.Take(10))
            {
                CliContext.Out("- " + reason);
            }

            return Task.FromResult(1);
        }

        var acceptance = new JsonObject
        {
            ["driver"] = driver,
            ["driver_version"] = driverVersion,
            ["kit_version"] = kitVersion,
            ["verify_record"] = Path.GetFileName(acceptedPath),
            ["verify_result_hash"] = accepted["result_hash"]?.DeepClone(),
            ["framework_commit"] = accepted["versions"]?["framework_commit"]?.DeepClone(),
            ["subjects"] = accepted["versions"]?["subjects"]?.DeepClone(),
            ["trials"] = accepted["trials"]?.DeepClone(),
            ["accepted_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
        var target = Path.Combine(framework, "kit", "accepted", driver + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? framework);
        File.WriteAllText(target, acceptance.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        CliContext.Out($"取り込みの記録を残しました：{target}（キットの記録 {Path.GetFileName(acceptedPath)}、result_hash {accepted["result_hash"]}）");
        return Task.FromResult(0);
    }

    /// <summary>取り込みに使えない理由（なければ空）。</summary>
    public static List<string> AcceptanceProblems(JsonObject record, string driverVersion, string kitVersion)
    {
        ArgumentNullException.ThrowIfNull(record);
        var why = new List<string>();
        if (!KitPlaces.RecordIntact(record))
        {
            why.Add("記録のハッシュが合わない（書き換えられた）");
        }

        if (record["set"]?.ToString() != "all")
        {
            why.Add("--set all でない");
        }

        if (record["passed"]?.GetValue<bool>() != true)
        {
            why.Add("不合格");
        }

        if (record["complete"]?.GetValue<bool>() != true)
        {
            why.Add("全検査・試行 100 回以上の実行でない");
        }

        if (record["versions"]?["framework_dirty"]?.GetValue<bool>() == true)
        {
            why.Add("手元に変更があるフレームワークで回した");
        }

        if (record["versions"]?["in_app_part_override"] is JsonValue)
        {
            why.Add("アプリの中の部品を差し替えて回した");
        }

        if (record["versions"]?["driver"]?.ToString() != driverVersion)
        {
            why.Add($"ドライバの版が違う（{record["versions"]?["driver"]}）");
        }

        if (record["versions"]?["kit"]?.ToString() != kitVersion)
        {
            why.Add($"キットの版が違う（{record["versions"]?["kit"]}）");
        }

        return why;
    }

    private static List<string> LatestVisibleRecords(string kitData, string driver)
    {
        var dir = KitPlaces.RecordsDir(kitData);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        return Directory.GetFiles(dir, "verify-*.json").OrderByDescending(f => f, StringComparer.Ordinal)
            .Where(f => JsonNode.Parse(File.ReadAllText(f)) is JsonObject r && r["set"]?.ToString() == "visible" && r["driver"]?.ToString() == driver)
            .Take(1).ToList();
    }

    private static async Task<string> PrepareWorktreeAsync(string framework, string path, CancellationToken cancellationToken)
    {
        if (Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")))
        {
            // 複製を、フレームワークのいまのコミットに合わせる（複製の HEAD は作ったときのコミットのまま）
            var head = await ProcessRunner.RunAsync("git", ["-C", framework, "rev-parse", "HEAD"], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false);
            head.EnsureSuccess("フレームワークのコミットを読む");
            (await ProcessRunner.RunAsync("git", ["-C", path, "checkout", "-q", "--detach", "--force", head.StandardOutput.Trim()], timeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("フレームワークの複製を戻す");
            (await ProcessRunner.RunAsync("git", ["-C", path, "clean", "-q", "-fdx", "-e", "artifacts"], timeout: TimeSpan.FromMinutes(2), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("フレームワークの複製を片付ける");
            return path;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? path);
        (await ProcessRunner.RunAsync("git", ["-C", framework, "worktree", "add", "-q", "--detach", path, "HEAD"], timeout: TimeSpan.FromMinutes(5), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("フレームワークの複製（git worktree）を作る");
        return path;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        if (!Directory.Exists(source))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or "node_modules"))
            {
                continue;
            }

            var to = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(to) ?? destination);
            File.Copy(file, to, overwrite: true);
        }
    }

    private static string DotnetExecutable()
    {
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet");
        return File.Exists(home) ? home : "dotnet";
    }

    private static Dictionary<string, string?> BuildEnvironment() => new(StringComparer.Ordinal)
    {
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_NOLOGO"] = "1",
        ["CustomAfterMicrosoftCommonTargets"] = null,
        ["CustomAfterMicrosoftCommonCrossTargetingTargets"] = null,
    };

    private static string AuthorSystemPrompt(string driver) => $"""
        あなたは Custos のアダプタ作成役（adapter_author）です。プラットフォーム {driver} のドライバを書きます。
        ドライバは、アプリと話す部品（利用者として話す部品、アプリの中の部品）と、基盤の生の記録から事実を作る部品です。判定はしません。
        守ること：
        - 作業場所の driver/ だけを書き換える。spec/、contract/、visible/、results/ は読むだけ。
        - ドライバの契約（contract/Drivers/Driver.cs、spec/driver-contract.md）と事実の形（contract/Facts/、spec/facts.md）に従う。
        - 題材の真実の記録（spec/truth-log.md）の書き出しの名前や置き場所を、ドライバのコードで参照しない（キットが調べて不合格にする）。
        - 判定器や適合テストの項目を、ドライバに書かない。
        - 宣言する能力は、実際にできるものだけにする（できない能力を宣言すると、キットが不合格にする）。
        """;

    private static string AuthorPrompt(string driver, int round, bool fromScratch)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"作成の {round} 回目です。\n\n");
        if (fromScratch && round == 1)
        {
            text.Append(CultureInfo.InvariantCulture, $"driver/ は空です。いまのドライバは見せません。契約と見える題材（visible/{driver}/）だけから、{driver} のドライバを書いてください。\n");
            text.Append("プロジェクトの形は、フレームワークがビルドできる形にします：driver/src/Custos.Drivers.WebSocketIO/Custos.Drivers.WebSocketIO.csproj（IDriver を実装する WebSocketIODriver）、\n");
            text.Append("利用者として話す部品 driver/src/Custos.Drivers.WebSocketIO.Client/、通信の読み解き driver/src/Custos.Drivers.WebSocketIO.Wire/、アプリの中の部品 driver/testapi/（Node のテスト用API）、driver/deploy/client.Dockerfile。\n");
        }
        else
        {
            text.Append("driver/ のドライバを直して、見える題材でキットに合格させてください。\n");
        }

        text.Append("前の回の結果：results/ のキットの記録（不合格の検査と問題の一覧）、feedback/build.txt（ビルドの誤り）、feedback/kit.txt（キットを回せなかったときの出力）。\n");
        text.Append("終わったら、何を変えたかを短くまとめてください。\n");
        return text.ToString();
    }
}
