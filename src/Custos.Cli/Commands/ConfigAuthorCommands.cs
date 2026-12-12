using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Onboarding;
using Custos.Core.Util;

namespace Custos.Cli.Commands;

/// <summary>
/// 設定作成役の使い方（設計書 第24.9〜24.10節、作業指示書 タスク10）：配管の修正、AI が遊ぶ観測、仕様の層の下書き。
/// 役は agents.yaml の config_author（既定値では、開発AIと別のモデル）。--agent を省くと代役（AI を使わず、決まった出力で流れを最後まで動かす）。
/// </summary>
public static class ConfigAuthorCommands
{
    /// <summary>直してよい配管の値（environment.yaml）。</summary>
    private static readonly string[] PlumbingKeys = ["app.port", "app.server_port", "app.socketio_path", "app.health_path", "app.data_dir", "app.db_file", "app.command", "app.user", "public_endpoint.port"];

    private const string PlumbingSchema = """
        {"type":"object","properties":{"changes":{"type":"array","items":{"type":"object","properties":{"key":{"type":"string","description":"app.port などの environment.yaml の経路"},"value":{"type":"string"},"reason":{"type":"string"},"evidence":{"type":"string","description":"根拠のファイルと行"}},"required":["key","value","reason","evidence"]}},"unconfirmed":{"type":"array","items":{"type":"string"}}},"required":["changes"]}
        """;

    private const string SpecSchema = """
        {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"file":{"type":"string","enum":["authority.yaml","invariants.yaml"]},"path":{"type":"string","description":"state.<キー>.visibility、phases.<局面>、invariants[] のどれか"},"value":{"type":"string","description":"visibility は owner/members/all/none、phases は { allowed: { <送り手>: [<イベント>] } }、invariants は { id: …, severity: …, stage: 1, category: …, description: …, sql: … }"},"basis":{"type":"array","items":{"type":"string","enum":["rules","code"]}},"evidence":{"type":"array","items":{"type":"string"},"description":"ルールの説明のファイルと行、またはコードのファイルと行"},"summary":{"type":"string"}},"required":["file","path","value","basis","evidence","summary"]}},"unconfirmed":{"type":"array","items":{"type":"string"}}},"required":["items"]}
        """;

    /// <summary>custos observe --driver ai：設定作成役が、画面だけを見て遊ぶ。</summary>
    internal static async Task<Observation> PlayAsync(CliContext context, CliArgs args, TimeSpan duration, CancellationToken cancellationToken)
    {
        var agent = AgentArgs.Resolve(context, args, "config_author");
        var run = context.Results.Begin("observe-ai", context.Config.Hash, context.Config.FileHashes);
        var observation = await context.Onboarding.ObserveAiAsync(run, agent, duration, (int)args.Number("steps", 30), cancellationToken).ConfigureAwait(false);
        run.WriteJson("observation.json", JsonNode.Parse(Json.Serialize(observation)));
        run.Seal("passed");
        return observation;
    }

    /// <summary>
    /// custos config-author plumbing：適合テストの失敗の内容と、アプリのコード（読むだけ）を渡し、environment.yaml の直し方を出させる。
    /// フレームワークが直した値を複製（別の検証用リポジトリとデータの置き場所）で試し、適合テストに通ったものを「AIによる推定」の印を付けて下書きにする。
    /// </summary>
    public static async Task<int> PlumbingAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var agent = AgentArgs.Resolve(context, args, "config_author");
        var verify = context.Workspace.VerifyRepo;
        var environmentPath = Path.Combine(verify, "config", "environment.yaml");
        var environmentText = await File.ReadAllTextAsync(environmentPath, cancellationToken).ConfigureAwait(false);
        var failures = LatestConformanceFailures(context.Workspace.DataDir);
        var attempts = Path.Combine(context.Workspace.DataDir, "onboarding", "init-attempts.jsonl");
        var prompt = new StringBuilder();
        prompt.AppendLine("検証環境でアプリを起動しましたが、適合テスト（段階0）に合格しません。environment.yaml の配管の値の直し方を出してください。");
        prompt.AppendLine("アプリのコードは /workspace にあります（読むだけ）。Dockerfile、compose のファイル、package.json、サーバーのコードを読んで、根拠を示してください。");
        prompt.AppendLine("直してよい値：" + string.Join("、", PlumbingKeys));
        prompt.AppendLine();
        prompt.AppendLine("いまの environment.yaml：");
        prompt.AppendLine(environmentText);
        prompt.AppendLine("失敗した項目：");
        prompt.AppendLine(failures.Count == 0 ? "（結果がない）" : string.Join("\n", failures));
        if (File.Exists(attempts))
        {
            prompt.AppendLine("これまでに試した値（init）：");
            prompt.AppendLine(string.Join("\n", (await File.ReadAllLinesAsync(attempts, cancellationToken).ConfigureAwait(false)).TakeLast(10)));
        }

        var run = context.Results.Begin("config-author-plumbing", context.Config.Hash, context.Config.FileHashes);
        var (output, error) = await context.Onboarding.ConfigAuthorAsync(run, agent, "plumbing", prompt.ToString(), PlumbingSchema, readCode: true, cancellationToken).ConfigureAwait(false);
        if (error != null)
        {
            run.Seal("failed");
            throw new CustosException("設定作成役を動かせませんでした：" + error);
        }

        // 代役：決まった出力（Socket.IO のパスの末尾の / を入れ替える）
        output ??= ScriptedPlumbing(context.Config);
        run.WriteJson("plumbing-proposal.json", output);
        var changes = (output["changes"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(c => (Key: c["key"]?.ToString() ?? string.Empty, Value: c["value"]?.ToString() ?? string.Empty, Reason: c["reason"]?.ToString() ?? string.Empty, Evidence: c["evidence"]?.ToString() ?? string.Empty))
            .ToList();
        var rejected = changes.Where(c => !PlumbingKeys.Contains(c.Key, StringComparer.Ordinal) || c.Value.Length == 0 || c.Evidence.Length == 0).ToList();
        changes = changes.Except(rejected).ToList();
        foreach (var bad in rejected)
        {
            CliContext.Out($"書式に合わないので捨てました：{bad.Key} = {bad.Value}（直してよい値の外か、根拠がない）");
        }

        if (changes.Count == 0)
        {
            run.Seal("failed");
            CliContext.Out("試す値がありません");
            return 1;
        }

        // 複製で試す（別の検証用リポジトリとデータの置き場所、別のプロジェクト名）
        var trial = Path.Combine(Path.GetTempPath(), "custos-plumbing-" + Guid.NewGuid().ToString("N"));
        var trialVerify = Path.Combine(trial, "verify");
        var trialData = Path.Combine(trial, "data");
        CopyDirectory(verify, trialVerify);
        var text = environmentText;
        foreach (var change in changes)
        {
            text = InitWriter.Replace(text, change.Key, change.Value);
        }

        var project = context.Config.Environment.Project + "-try";
        text = InitWriter.Replace(text, "project", project);
        await File.WriteAllTextAsync(Path.Combine(trialVerify, "config", "environment.yaml"), text, cancellationToken).ConfigureAwait(false);
        var sub = new SubCustos(trialVerify, context.Workspace.AppRepo, trialData, context.Workspace.FrameworkRepo);
        var passed = false;
        try
        {
            var up = await sub.RunAsync("config-author", ["up"], TimeSpan.FromMinutes(60), cancellationToken).ConfigureAwait(false);
            if (up.Succeeded)
            {
                var conformance = await sub.RunAsync("config-author", ["conformance", "--stage", "0"], TimeSpan.FromMinutes(30), cancellationToken).ConfigureAwait(false);
                passed = conformance.Succeeded;
            }
        }
        finally
        {
            await sub.RunAsync("config-author", ["down"], TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
        }

        if (!passed)
        {
            run.Seal("failed");
            CliContext.Out($"直した値でも適合テストに合格しませんでした（{string.Join("、", changes.Select(c => $"{c.Key}={c.Value}"))}）。下書きにはしません。試した場所：{trial}");
            return 1;
        }

        var index = DraftIndex.Load(verify);
        var items = index.Items.ToList();
        foreach (var change in changes)
        {
            var item = new DraftItem(DraftItem.MakeId("environment.yaml", change.Key, change.Value), "environment.yaml", change.Key, change.Value, DraftDirection.Neutral, ["code", "ai"], Certainty.Ai, [change.Evidence], DraftStatus.Pending,
                $"配管 {change.Key} を {change.Value} にする（設定作成役 {agent.Label} の提案。複製で適合テストに合格した）：{change.Reason}");
            items.RemoveAll(i => i.Id == item.Id && i.Status == DraftStatus.Pending);
            items.Add(item);
        }

        (index with { Items = items }).Save(verify);
        Directory.Delete(trial, recursive: true);
        run.Seal("passed");
        CliContext.Out($"直した値で適合テストに合格しました。{changes.Count} 項目を下書き（AIによる推定）にしました。custos draft list --pending で確かめ、custos draft accept で取り込んでください");
        return 0;
    }

    /// <summary>
    /// custos config-author spec --rules &lt;ファイル,...&gt;：人間が示したルールの説明、観測の要約（イベントの一覧、路、交差の組）、アプリのコード（読むだけ）を渡し、
    /// 可視性（特に「人間が決める」の組）、局面、不変条件の下書きを出させる。項目ごとに根拠を必ず書かせ、ルールの説明に根拠がない項目には印を付ける。
    /// </summary>
    public static async Task<int> SpecAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var agent = AgentArgs.Resolve(context, args, "config_author");
        var verify = context.Workspace.VerifyRepo;
        var index = DraftIndex.Load(verify);
        var rules = (args.Get("rules") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (rules.Count == 0 && !agent.IsScripted)
        {
            throw new CustosException("--rules に、ルールの説明（ルールブック、README、カードの定義）のファイルを指定してください（仕様の下書きの根拠にする）");
        }

        var prompt = new StringBuilder();
        prompt.AppendLine("このアプリの仕様の層（誰が何を見てよいか、局面ごとに許す操作、不変条件）の下書きを作ってください。");
        prompt.AppendLine("根拠は、下のルールの説明（ファイル名:行）を最優先にしてください。ルールの説明にない項目は、コード（/workspace。読むだけ）を根拠にし、basis に code とだけ書いてください。");
        prompt.AppendLine("観測は「いまの実装がこう動いている」という事実で、仕様の根拠になりません（不具合をそのまま写すことがある）。");
        foreach (var file in rules)
        {
            var path = Path.GetFullPath(file);
            var lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
            prompt.AppendLine();
            prompt.AppendLine(CultureInfo.InvariantCulture, $"## ルールの説明：{Path.GetFileName(path)}");
            for (var i = 0; i < lines.Length; i++)
            {
                prompt.AppendLine(CultureInfo.InvariantCulture, $"{Path.GetFileName(path)}:{i + 1}: {lines[i]}");
            }
        }

        prompt.AppendLine();
        prompt.AppendLine("## 観測の要約（状態キーと、人間が決める組）");
        foreach (var key in context.Config.State.Keys.Values.Where(k => k.Source is SocketSource))
        {
            var source = (SocketSource)key.Source;
            prompt.AppendLine(CultureInfo.InvariantCulture, $"- 状態キー {key.Name}：{string.Join("、", source.Events)} の {source.Path}");
        }

        foreach (var item in index.Items.Where(i => i.Status == DraftStatus.Decide))
        {
            prompt.AppendLine("- 人間が決める：" + item.Summary);
        }

        prompt.AppendLine("イベント（入力）：" + string.Join("、", context.Config.Authority.Inputs.Keys));
        var run = context.Results.Begin("config-author-spec", context.Config.Hash, context.Config.FileHashes);
        var (output, error) = await context.Onboarding.ConfigAuthorAsync(run, agent, "spec", prompt.ToString(), SpecSchema, readCode: true, cancellationToken).ConfigureAwait(false);
        if (error != null)
        {
            run.Seal("failed");
            throw new CustosException("設定作成役を動かせませんでした：" + error);
        }

        output ??= ScriptedSpec(index);
        run.WriteJson("spec-proposal.json", output);
        var accepted = new List<DraftItem>();
        var problems = new List<string>();
        foreach (var raw in (output["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var file = raw["file"]?.ToString() ?? string.Empty;
            var path = raw["path"]?.ToString() ?? string.Empty;
            var value = raw["value"]?.ToString() ?? string.Empty;
            var basis = (raw["basis"] as JsonArray ?? []).Select(b => b?.ToString() ?? string.Empty).Where(b => b is "rules" or "code").Distinct(StringComparer.Ordinal).ToList();
            var evidence = (raw["evidence"] as JsonArray ?? []).Select(e => e?.ToString() ?? string.Empty).Where(e => e.Length > 0).ToList();
            var summary = raw["summary"]?.ToString() ?? string.Empty;
            var direction = Check(context.Config, file, path, value, basis, evidence, out var problem);
            if (problem != null)
            {
                problems.Add($"{file} {path}：{problem}");
                continue;
            }

            basis.Add("ai");
            accepted.Add(new DraftItem(DraftItem.MakeId(file, path, value), file, path, value, direction, basis, Certainty.Ai, evidence, DraftStatus.Pending,
                $"{summary}（設定作成役 {agent.Label}。{(basis.Contains("rules") ? "ルールの説明に根拠あり" : "ルールの説明に根拠なし：コードだけ")}）"));
        }

        var items = index.Items.Where(i => accepted.All(a => a.Id != i.Id)).ToList();
        items.AddRange(accepted);
        (index with { Items = items }).Save(verify);
        run.WriteJson("spec-problems.json", new JsonArray(problems.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()));
        run.Seal("passed");
        CliContext.Out($"仕様の層の下書き {accepted.Count} 項目を drafts/index.yaml に足しました（書式に合わず捨てたもの {problems.Count} 件）。custos draft list --pending で確かめてください");
        foreach (var problem in problems)
        {
            CliContext.Out("  捨てた：" + problem);
        }

        return 0;
    }

    /// <summary>仕様の層の項目の書式を確かめ、向きを決める（作業指示書 付録C）。</summary>
    private static DraftDirection Check(ConfigSet config, string file, string path, string value, List<string> basis, List<string> evidence, out string? problem)
    {
        problem = null;
        if (basis.Count == 0 || evidence.Count == 0)
        {
            problem = "根拠（basis と evidence）がない";
            return DraftDirection.Loosen;
        }

        if (file == "authority.yaml" && path.StartsWith("state.", StringComparison.Ordinal) && path.EndsWith(".visibility", StringComparison.Ordinal))
        {
            var key = path["state.".Length..^".visibility".Length];
            if (!config.State.Keys.ContainsKey(key))
            {
                problem = "状態キーがない：" + key;
            }

            return value switch
            {
                "owner" or "none" => DraftDirection.Neutral,
                "members" or "all" => DraftDirection.Loosen,
                _ => Fail(out problem, "visibility は owner、members、all、none のどれか"),
            };
        }

        if (file == "authority.yaml" && path.StartsWith("phases.", StringComparison.Ordinal))
        {
            return value.Contains("allowed", StringComparison.Ordinal) ? DraftDirection.Loosen : Fail(out problem, "phases は { allowed: { <送り手>: [<イベント>] } } の形");
        }

        if (file == "invariants.yaml" && path == "invariants[]")
        {
            return value.Contains("id:", StringComparison.Ordinal) && (value.Contains("sql:", StringComparison.Ordinal) || value.Contains("sent_sql:", StringComparison.Ordinal)) ? DraftDirection.Tighten : Fail(out problem, "invariants は id と sql（または sent_sql）を持つ");
        }

        problem = "書き先が仕様の層（可視性、局面、不変条件）でない";
        return DraftDirection.Loosen;
    }

    private static DraftDirection Fail(out string? problem, string message)
    {
        problem = message;
        return DraftDirection.Loosen;
    }

    /// <summary>代役の配管の提案（決まった出力）：Socket.IO のパスの末尾の / を入れ替える。</summary>
    private static JsonObject ScriptedPlumbing(ConfigSet config)
    {
        var path = config.Environment.App.SocketIoPath;
        var toggled = path.EndsWith('/') ? path.TrimEnd('/') : path + "/";
        return new JsonObject
        {
            ["changes"] = new JsonArray(new JsonObject { ["key"] = "app.socketio_path", ["value"] = toggled, ["reason"] = "代役（AI を使わない決まった提案）：末尾の / を入れ替える", ["evidence"] = "scripted" }),
        };
    }

    /// <summary>代役の仕様の提案（決まった出力）：人間が決める可視性の組を「本人だけ」にする（根拠はコードとし、ルールの説明に根拠なしの印が付く）。</summary>
    private static JsonObject ScriptedSpec(DraftIndex index) => new()
    {
        ["items"] = new JsonArray(index.Items.Where(i => i.Status == DraftStatus.Decide && i.Path.EndsWith(".visibility", StringComparison.Ordinal))
            .Select(i => (JsonNode?)new JsonObject { ["file"] = "authority.yaml", ["path"] = i.Path, ["value"] = "owner", ["basis"] = new JsonArray("code"), ["evidence"] = new JsonArray("scripted"), ["summary"] = "代役（決まった出力）：人間が決める組を本人だけにする" }).ToArray()),
    };

    private static List<string> LatestConformanceFailures(string dataDir)
    {
        var run = SubCustos.LatestRun(dataDir, "conformance");
        var file = run == null ? null : Path.Combine(run, "conformance.json");
        if (file == null || !File.Exists(file))
        {
            return [];
        }

        var report = JsonNode.Parse(File.ReadAllText(file));
        return (report?["results"] as JsonArray ?? []).OfType<JsonObject>().Where(r => r["verdict"]?.ToString() is "fail" or "error")
            .Select(r => $"{r["id"]}：{r["summary"]}").ToList();
    }

    private static void CopyDirectory(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.StartsWith(".git", StringComparison.Ordinal))
            {
                continue;
            }

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? destination);
            File.Copy(file, target, overwrite: true);
        }
    }
}
