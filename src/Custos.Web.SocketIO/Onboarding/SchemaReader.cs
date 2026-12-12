using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Onboarding;
using Custos.Core.Util;

namespace Custos.Web.SocketIO.Onboarding;

/// <summary>
/// DB のスキーマを、管理側の部品（db.query。読み取り専用）で読む（設計書 第24.10節、第24.11節）。
/// sqlite_master、PRAGMA table_info、PRAGMA foreign_key_list を使う。
/// </summary>
public static class SchemaReader
{
    /// <summary>読む。</summary>
    public static async Task<DbSchema> ReadAsync(Lab.Lab lab, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lab);
        var names = await lab.QueryAsync("SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name", cancellationToken).ConfigureAwait(false);
        var tables = new List<DbTable>();
        foreach (var row in (names["rows"] as JsonArray ?? []).OfType<JsonArray>())
        {
            var name = row[0]?.ToString() ?? string.Empty;
            if (name.Length == 0 || name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var literal = "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'";
            var info = await lab.QueryAsync($"SELECT name, type, \"notnull\", pk FROM pragma_table_info({literal})", cancellationToken).ConfigureAwait(false);
            var columns = (info["rows"] as JsonArray ?? []).OfType<JsonArray>()
                .Select(r => new DbColumn(r[0]?.ToString() ?? string.Empty, r[1]?.ToString() ?? string.Empty, Int(r[2]) != 0, Int(r[3]))).ToList();
            var keys = await lab.QueryAsync($"SELECT \"from\", \"table\", \"to\" FROM pragma_foreign_key_list({literal})", cancellationToken).ConfigureAwait(false);
            var foreignKeys = (keys["rows"] as JsonArray ?? []).OfType<JsonArray>()
                .Select(r => new DbForeignKey(r[0]?.ToString() ?? string.Empty, r[1]?.ToString() ?? string.Empty, r[2]?.ToString() ?? "rowid")).ToList();
            tables.Add(new DbTable(name, columns, foreignKeys));
        }

        return new DbSchema(tables);
    }

    private static int Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<long>(out var l) ? (int)l : int.TryParse(node?.ToString(), out var i) ? i : 0;

    /// <summary>
    /// state.yaml が検証用リポジトリにないとき、DB のスキーマから状態キーを作り、&lt;data&gt;/generated/state.yaml に置く（設計書 第24.11節）。
    /// 検証用リポジトリには書かない。スキーマも &lt;data&gt;/generated/db-schema.json に残す（下書きと構造の検査が使う）。返り値は作った場所。
    /// </summary>
    public static async Task<string?> GenerateStateAsync(Lab.Lab lab, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lab);
        var schema = await ReadAsync(lab, cancellationToken).ConfigureAwait(false);
        var dir = ConfigLoader.GeneratedDir(lab.Workspace.DataDir);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "db-schema.json"), Json.Serialize(schema.ToJson()), cancellationToken).ConfigureAwait(false);
        if (lab.Config.StateOrigin == "file")
        {
            return null;
        }

        var path = Path.Combine(dir, "state.yaml");
        var yaml = schema.StateYaml($"DB のスキーマから custos が作った状態キー（{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC）。検証用リポジトリの config/state.yaml を置くと、こちらは使わない。\n直したいときは、この内容を config/state.yaml に写して直す（設計書 第24.11節）。");
        await File.WriteAllTextAsync(path, yaml, cancellationToken).ConfigureAwait(false);
        return path;
    }
}
