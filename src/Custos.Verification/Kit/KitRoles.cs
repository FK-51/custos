using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Verification.Kit;

/// <summary>
/// 適合キットの作成役（作業指示書 タスク9）：アダプタ作成役（adapter_author）と題材作成役（kit_author）。割り当ては kit/agents.yaml（agents.yaml と同じ書き方）。
/// differ の制約は、反していれば誤りにする（on_violation に関わらず、作成役の二つは同じエージェントとモデルにしない）。
/// </summary>
public static class KitRoles
{
    /// <summary>アダプタ作成役。</summary>
    public const string AdapterAuthor = "adapter_author";

    /// <summary>題材作成役。</summary>
    public const string KitAuthor = "kit_author";

    /// <summary>kit/agents.yaml を読み、制約を確かめる。</summary>
    public static AgentsConfig Load(string frameworkRepo)
    {
        var path = Path.Combine(frameworkRepo, "kit", "agents.yaml");
        if (!File.Exists(path))
        {
            throw new CustosException("作成役の割り当てがありません：" + path);
        }

        var errors = new ConfigErrors();
        var config = ConfigParsers.ParseAgents(YamlDocument.Wrap(ConfigDefaults.Load(File.ReadAllText(path), "agents.yaml"), "kit/agents.yaml", errors))
            ?? throw new CustosException("kit/agents.yaml を読めません");
        if (errors.Any)
        {
            throw new CustosException("kit/agents.yaml の誤り：" + string.Join("; ", errors.Items));
        }

        var problems = Problems(config);
        if (problems.Count > 0)
        {
            throw new CustosException(string.Join("; ", problems));
        }

        return config;
    }

    /// <summary>制約の違反（作成役の二つが割り当てにあること、differ に作成役の二つが入っていること、differ の役どうしでエージェントとモデルの組が違うこと）。</summary>
    public static List<string> Problems(AgentsConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var problems = new List<string>();
        foreach (var role in new[] { AdapterAuthor, KitAuthor })
        {
            if (!config.Roles.ContainsKey(role))
            {
                problems.Add($"kit/agents.yaml の roles に {role} がありません");
            }
        }

        if (!config.Differ.Any(group => group.Contains(AdapterAuthor, StringComparer.Ordinal) && group.Contains(KitAuthor, StringComparer.Ordinal)))
        {
            problems.Add($"kit/agents.yaml の constraints に differ: [{AdapterAuthor}, {KitAuthor}] がありません");
        }

        foreach (var group in config.Differ)
        {
            var same = group.Select(role => AgentSelection.Configured(config, role)).GroupBy(a => a.Label, StringComparer.Ordinal).Where(g => g.Count() > 1);
            foreach (var pair in same)
            {
                problems.Add($"differ に反しています：{string.Join(" と ", pair.Select(a => a.Role))} が同じエージェントとモデル（{pair.Key}）です");
            }
        }

        return problems;
    }
}

/// <summary>
/// 作成役に見せる作業場所（作業指示書 タスク9 の2〜4）。アダプタ作成役には、ドライバの契約と事実の形の文書、見える題材とその真実の記録、作業用のドライバの複製、
/// 見える題材での結果だけを置く。題材作成役には、文書と見える題材（見本）と、題材を書く場所だけを置く（ドライバのコードは置かない）。
/// 隠しの題材、隠しの変異、キットのコード、検証設定、ほかのアプリは置かない。指示のファイル（CLAUDE.md など）は写さない。
/// </summary>
public static class AuthoringWorkspace
{
    private static readonly string[] SkippedNames = ["bin", "obj", "node_modules", "artifacts", ".git", "CLAUDE.md", "CLAUDE.local.md", ".claude", "AGENTS.md", "AGENTS.override.md", ".codex", "GEMINI.md", ".gemini"];

    /// <summary>
    /// アダプタ作成役の作業場所を target に作る。fromScratch なら、ドライバの複製の代わりに空の作業場所（driver/）にする（タスク11：いまのドライバを見せない）。
    /// visibleRecords は、見える題材だけで回したキットの結果（--set visible の記録）。
    /// </summary>
    public static void PrepareAdapterAuthor(string frameworkRepo, string driver, string target, bool fromScratch, IReadOnlyList<string> visibleRecords)
    {
        ArgumentNullException.ThrowIfNull(visibleRecords);
        Reset(target);
        Copy(Path.Combine(frameworkRepo, "kit", "spec"), Path.Combine(target, "spec"));
        Copy(Path.Combine(frameworkRepo, "kit", "visible", driver), Path.Combine(target, "visible", driver));
        // 契約の C# の定義（読むだけ）
        Copy(Path.Combine(frameworkRepo, "src", "Custos.Core", "Drivers"), Path.Combine(target, "contract", "Drivers"));
        Copy(Path.Combine(frameworkRepo, "src", "Custos.Core", "Facts"), Path.Combine(target, "contract", "Facts"));
        var work = Path.Combine(target, "driver");
        if (fromScratch)
        {
            Directory.CreateDirectory(work);
        }
        else
        {
            Copy(Path.Combine(frameworkRepo, "drivers", driver), work);
        }

        var results = Path.Combine(target, "results");
        Directory.CreateDirectory(results);
        foreach (var record in visibleRecords)
        {
            var node = JsonNode.Parse(File.ReadAllText(record)) as JsonObject;
            if (node?["set"]?.ToString() != "visible")
            {
                throw new CustosException("アダプタ作成役には、見える題材だけで回した結果（--set visible）しか渡せません：" + record);
            }

            File.Copy(record, Path.Combine(results, Path.GetFileName(record)), overwrite: true);
        }
    }

    /// <summary>題材作成役の作業場所を target に作る（文書、見える題材の見本、題材を書く場所 subject/）。</summary>
    public static void PrepareKitAuthor(string frameworkRepo, string driver, string target)
    {
        Reset(target);
        Copy(Path.Combine(frameworkRepo, "kit", "spec"), Path.Combine(target, "spec"));
        Copy(Path.Combine(frameworkRepo, "kit", "visible", driver), Path.Combine(target, "examples", driver));
        Directory.CreateDirectory(Path.Combine(target, "subject"));
    }

    private static void Reset(string target)
    {
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        Directory.CreateDirectory(target);
    }

    private static void Copy(string source, string destination)
    {
        if (!Directory.Exists(source))
        {
            return;
        }

        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => SkippedNames.Contains(part, StringComparer.Ordinal)))
            {
                continue;
            }

            var to = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(to) ?? destination);
            File.Copy(file, to, overwrite: true);
        }
    }
}
