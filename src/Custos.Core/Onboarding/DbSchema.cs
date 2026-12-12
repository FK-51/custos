using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Custos.Core.Onboarding;

/// <summary>DB の列（SQLite の PRAGMA table_info）。PrimaryKey は主キーの中の順番（主キーでなければ 0）。</summary>
public sealed record DbColumn(string Name, string Type, bool NotNull, int PrimaryKey);

/// <summary>外部キー（PRAGMA foreign_key_list）。Column の値が Table の To を指す。</summary>
public sealed record DbForeignKey(string Column, string Table, string To);

/// <summary>DB の表。</summary>
public sealed record DbTable(string Name, IReadOnlyList<DbColumn> Columns, IReadOnlyList<DbForeignKey> ForeignKeys)
{
    /// <summary>行を指す列（主キーが1列ならその列、なければ rowid）。</summary>
    public string RowKey => Columns.Where(c => c.PrimaryKey > 0).ToList() is { Count: 1 } pk ? pk[0].Name : "rowid";
}

/// <summary>
/// DB のスキーマ（設計書 第24.10節、第24.11節）。管理側の部品（Custos.Agent.Ops の db.query）で、
/// sqlite_master、PRAGMA table_info、PRAGMA foreign_key_list を読んで作る。
/// </summary>
public sealed partial record DbSchema(IReadOnlyList<DbTable> Tables)
{
    /// <summary>フレームワークの表とみなして除く名前（SQLite の内部の表、マイグレーションの記録）。</summary>
    public static bool IsInternal(string table) =>
        table.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
        || table.Equals("_prisma_migrations", StringComparison.OrdinalIgnoreCase)
        || table.Equals("__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase)
        || table.Equals("knex_migrations", StringComparison.OrdinalIgnoreCase)
        || table.Equals("knex_migrations_lock", StringComparison.OrdinalIgnoreCase);

    /// <summary>表を名前で引く。</summary>
    public DbTable? Table(string name) => Tables.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>JSON にする（データの置き場所に残す）。</summary>
    public JsonObject ToJson() => new()
    {
        ["tables"] = new JsonArray(Tables.Select(t => (JsonNode?)new JsonObject
        {
            ["name"] = t.Name,
            ["columns"] = new JsonArray(t.Columns.Select(c => (JsonNode?)new JsonObject { ["name"] = c.Name, ["type"] = c.Type, ["not_null"] = c.NotNull, ["pk"] = c.PrimaryKey }).ToArray()),
            ["foreign_keys"] = new JsonArray(t.ForeignKeys.Select(f => (JsonNode?)new JsonObject { ["column"] = f.Column, ["table"] = f.Table, ["to"] = f.To }).ToArray()),
        }).ToArray()),
    };

    /// <summary>JSON から読む。</summary>
    public static DbSchema FromJson(JsonNode? node)
    {
        var tables = new List<DbTable>();
        foreach (var t in (node?["tables"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var columns = (t["columns"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(c => new DbColumn(c["name"]?.ToString() ?? string.Empty, c["type"]?.ToString() ?? string.Empty, c["not_null"]?.GetValue<bool>() ?? false, c["pk"]?.GetValue<int>() ?? 0)).ToList();
            var keys = (t["foreign_keys"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => new DbForeignKey(f["column"]?.ToString() ?? string.Empty, f["table"]?.ToString() ?? string.Empty, f["to"]?.ToString() ?? string.Empty)).ToList();
            tables.Add(new DbTable(t["name"]?.ToString() ?? string.Empty, columns, keys));
        }

        return new DbSchema(tables);
    }

    /// <summary>識別子の名前を、状態キーの書き方（小文字と _）にする（reconnectToken → reconnect_token、GameLogAction → game_log_action）。</summary>
    public static string SnakeCase(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var spaced = CamelBoundary().Replace(name, "$1_$2");
        spaced = AcronymBoundary().Replace(spaced, "$1_$2");
        var cleaned = NonWord().Replace(spaced.ToLowerInvariant(), "_").Trim('_');
        if (cleaned.Length == 0 || !char.IsAsciiLetterLower(cleaned[0]))
        {
            cleaned = "t_" + cleaned;
        }

        return MultiUnderscore().Replace(cleaned, "_");
    }

    /// <summary>SQLite の型名から、状態の型（state.yaml の type）を推定する。</summary>
    public static string StateType(DbColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        var type = column.Type.ToUpperInvariant();
        var name = column.Name;
        if (column.PrimaryKey > 0 || name.Equals("id", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Id", StringComparison.Ordinal) || name.EndsWith("_id", StringComparison.OrdinalIgnoreCase))
        {
            return "id";
        }

        if (type.Contains("INT", StringComparison.Ordinal))
        {
            return name.StartsWith("is", StringComparison.Ordinal) && name.Length > 2 && char.IsUpper(name[2]) ? "bool" : "int";
        }

        if (type.Contains("REAL", StringComparison.Ordinal) || type.Contains("FLOA", StringComparison.Ordinal) || type.Contains("DOUB", StringComparison.Ordinal) || type.Contains("NUMERIC", StringComparison.Ordinal) || type.Contains("DECIMAL", StringComparison.Ordinal))
        {
            return "float";
        }

        if (type.Contains("BOOL", StringComparison.Ordinal))
        {
            return "bool";
        }

        if (type.Contains("DATE", StringComparison.Ordinal) || type.Contains("TIME", StringComparison.Ordinal))
        {
            return "timestamp";
        }

        if (name.EndsWith("Json", StringComparison.Ordinal) || name.EndsWith("_json", StringComparison.OrdinalIgnoreCase) || type.Contains("JSON", StringComparison.Ordinal))
        {
            return "json";
        }

        return "string";
    }

    /// <summary>識別子を SQL に書くときの引用（"name"）。</summary>
    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// DB のスキーマから、状態キー（state.yaml）を作る（設計書 第24.11節）。キーは「表.列」（小文字と _）、per は表の名前、
    /// 読み方は「行を指す列、その列」を返す SQL。主キーの列そのものと、内部の表は除く。決定性の宣言は最も厳しい側（何も除かない）。
    /// </summary>
    public string StateYaml(string comment)
    {
        var builder = new StringBuilder();
        foreach (var line in comment.Split('\n'))
        {
            builder.AppendLine("# " + line);
        }

        builder.AppendLine("version: 1");
        builder.AppendLine("state:");
        var used = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var table in Tables.Where(t => !IsInternal(t.Name)).OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var per = SnakeCase(table.Name);
            foreach (var column in table.Columns.Where(c => c.Name != table.RowKey))
            {
                var key = per + "." + SnakeCase(column.Name);
                if (!used.Add(key))
                {
                    continue;
                }

                var sql = $"SELECT {Quote(table.RowKey)}, {Quote(column.Name)} FROM {Quote(table.Name)}";
                builder.AppendLine(CultureInfo.InvariantCulture, $"  {key}: {{ type: {StateType(column)}, per: {per}, source: {{ sql: '{sql.Replace("'", "''", StringComparison.Ordinal)}' }} }}");
                count++;
            }
        }

        if (count == 0)
        {
            builder.AppendLine("  {}");
        }

        builder.AppendLine("determinism:");
        builder.AppendLine("  volatile: []");
        builder.AppendLine("  normalize: { ids: none, sort: [] }");
        return builder.ToString().Replace("state:\n  {}", "state: {}", StringComparison.Ordinal);
    }

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex CamelBoundary();

    [GeneratedRegex("([A-Z])([A-Z][a-z])")]
    private static partial Regex AcronymBoundary();

    [GeneratedRegex("[^a-z0-9_]+")]
    private static partial Regex NonWord();

    [GeneratedRegex("_+")]
    private static partial Regex MultiUnderscore();
}
