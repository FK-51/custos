using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Scenarios;
using Custos.Core.Util;

namespace Custos.Core.Calibration;

/// <summary>
/// 校正用バグ1件（設計書 第19章）。検証用リポジトリの seeds/&lt;ID&gt;/ に、目印のないパッチ（patch.diff）、
/// 確認用シナリオ（confirm.yaml。探索役には見せない）、対応表（meta.yaml：種類、説明、クラッシュ系か）を置く。
/// </summary>
public sealed record SeedDefinition(string Id, string Kind, string Description, string PatchPath, string ConfirmPath, bool Crash, string? Origin);

/// <summary>品質チェックの結果（第19.5節）と層（第19.11節）。</summary>
public sealed record SeedCheckResult(string Id, bool Applies, bool Effective, bool Trivial, string Reach, string Visibility, string Detail, long? RngSeed = null)
{
    /// <summary>層（到達の難しさ × 目立ち度）。</summary>
    public string Layer => $"{Reach}{Visibility}";

    /// <summary>使えるか（効いていて、自明すぎない）。</summary>
    public bool Usable => Applies && Effective && !Trivial;
}

/// <summary>校正用バグの置き場所と使用済みの記録（第19.8節）。</summary>
public static class SeedStore
{
    /// <summary>読む。</summary>
    public static IReadOnlyList<SeedDefinition> Load(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var root = Path.Combine(workspace.VerifyRepo, "seeds");
        var list = new List<SeedDefinition>();
        if (!Directory.Exists(root))
        {
            return list;
        }

        foreach (var dir in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            var meta = Path.Combine(dir, "meta.yaml");
            if (!File.Exists(meta))
            {
                continue;
            }

            var errors = new ConfigErrors();
            var node = YamlDocument.Parse(File.ReadAllText(meta), Path.GetFileName(dir) + "/meta.yaml", errors);
            var json = node == null ? null : Scenario.ToJson(node) as JsonObject;
            if (json == null || errors.Any)
            {
                throw new CustosException($"{dir}/meta.yaml を読めません：{string.Join("; ", errors.Items)}");
            }

            list.Add(new SeedDefinition(
                Path.GetFileName(dir),
                json["kind"]?.ToString() ?? "unknown",
                json["description"]?.ToString() ?? string.Empty,
                Path.Combine(dir, "patch.diff"),
                Path.Combine(dir, json["confirm"]?.ToString() ?? "confirm.yaml"),
                json["crash"]?.GetValue<bool>() == true,
                json["origin"]?.ToString()));
        }

        return list;
    }

    private static string UsedPath(Workspace workspace) => Path.Combine(workspace.DataDir, "calibration", "used.json");

    /// <summary>品質チェックの結果の置き場所（data/calibration/seeds-check.json。校正が層の割り当てに使う）。</summary>
    public static string ChecksPath(Workspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return Path.Combine(workspace.DataDir, "calibration", "seeds-check.json");
    }

    /// <summary>
    /// 品質チェックの結果を ID ごとに足し合わせて保存する（同じ ID は新しい結果で置き換える）。以前は最後に実行した分で上書きしていたので、
    /// 一部の校正用バグだけを確かめ直すと、ほかの校正用バグの層が校正で「unknown」になっていた。
    /// </summary>
    public static IReadOnlyList<SeedCheckResult> SaveChecks(string path, IReadOnlyList<SeedCheckResult> results)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(results);
        var merged = LoadChecks(path).ToDictionary(c => c.Id, StringComparer.Ordinal);
        foreach (var result in results)
        {
            merged[result.Id] = result;
        }

        var list = merged.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllText(path, Json.Serialize(list));
        return list;
    }

    /// <summary>品質チェックの結果を読む（なければ空）。</summary>
    public static IReadOnlyList<SeedCheckResult> LoadChecks(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<List<SeedCheckResult>>(File.ReadAllText(path), Json.Options) ?? [] : [];
    }

    /// <summary>使用済みの ID。</summary>
    public static HashSet<string> Used(Workspace workspace)
    {
        var path = UsedPath(workspace);
        return File.Exists(path) ? (JsonNode.Parse(File.ReadAllText(path)) as JsonArray ?? []).Select(n => n?.ToString() ?? string.Empty).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>使用済みにする（再利用しない）。</summary>
    public static void MarkUsed(Workspace workspace, IEnumerable<string> ids)
    {
        var used = Used(workspace);
        used.UnionWith(ids);
        var path = UsedPath(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? workspace.DataDir);
        File.WriteAllText(path, new JsonArray(used.Order(StringComparer.Ordinal).Select(u => (JsonNode?)JsonValue.Create(u)).ToArray()).ToJsonString());
    }

    /// <summary>パッチを当てた複製を作り、コミットする（イメージのタグが変わるように）。返り値は複製のディレクトリ。</summary>
    public static async Task<string> PrepareCloneAsync(Workspace workspace, IReadOnlyList<SeedDefinition> seeds, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(seeds);
        var dir = Path.Combine(workspace.DataDir, "calibration", "builds", name);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dir) ?? workspace.DataDir);
        (await ProcessRunner.RunAsync("git", ["clone", "--quiet", "--no-hardlinks", workspace.AppRepo, dir], timeout: TimeSpan.FromMinutes(5), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("校正用の複製");
        await ProcessRunner.RunAsync("git", ["-C", dir, "remote", "remove", "origin"], timeout: TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var seed in seeds)
        {
            (await ProcessRunner.RunAsync("git", ["-C", dir, "apply", "--index", seed.PatchPath], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess($"校正用バグ {seed.Id} のパッチ");
        }

        // コミットのメッセージにもバグの ID や目印を書かない（第19.4節）
        (await ProcessRunner.RunAsync("git", ["-C", dir, "-c", "user.name=custos", "-c", "user.email=custos@localhost", "commit", "--quiet", "-m", "update"], timeout: TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false)).EnsureSuccess("校正用の複製のコミット");
        return dir;
    }
}
