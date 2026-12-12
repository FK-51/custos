using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Judging;
using Custos.Core.Onboarding;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Core.Foundations;

namespace Custos.Verification.Onboarding;

/// <summary>
/// 宣言なしで回る検査（設計書 第24.11節、作業指示書 タスク7）。判定器が動かした通信（いまのセッションの記録）と、観測の記録の両方に回す。
/// 起動していれば、DB の列の資格情報の候補（名前による）を予測できる秘密の検査にかけ、構造から決まる不変条件（外部キーの整合、連番の欠け）を調べる。
/// 構造の検査は候補（段階2）として出す（登録簿に自動では入れない。下書きの不変条件を人間が取り込むと、段階1の判定になる）。
/// </summary>
public static class UndeclaredProber
{
    /// <summary>数の列とみなす名前（連番の欠けの検査）。</summary>
    private static readonly string[] SequenceSuffixes = ["seq", "sequence", "sequencenumber", "number", "num", "no", "index", "idx", "order", "turn", "round", "step"];

    /// <summary>回す。</summary>
    public static async Task<IReadOnlyList<Finding>> RunAsync(IPlatform platform, ConfigSet config, Run run, IReadOnlyList<Observation> observations, Func<Observation, IReadOnlyList<ObservedMessage>> messagesOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(messagesOf);
        var all = new List<Observation>(observations);
        if (platform.Foundation.HasSession && !all.Any(o => o.Session == platform.Foundation.SessionId && o.FromSeq <= 1))
        {
            // いまのセッションの記録全体（判定器が動かした通信）
            all.Add(new Observation("session-" + platform.Foundation.SessionId, "judges", null, platform.Foundation.SessionId, Path.Combine(platform.Workspace.RecordsDir, platform.Foundation.SessionId), 1, platform.Foundation.TrafficSeq(), platform.Foundation.SessionStartedAt, DateTimeOffset.UtcNow, 0, null, Observation.RawRange));
        }

        var findings = new List<Finding>();
        var report = new JsonObject();
        DbSchema? schema = null;
        if (platform.Foundation.HasSession)
        {
            try
            {
                schema = await platform.Foundation.ReadSchemaAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (CustosException e)
            {
                report["schema_error"] = e.Message;
            }
        }

        // セッションごとに分けて回す（別のセッションの接続を、同じ受け手と取り違えないため）
        var credentialsAll = new List<CredentialCandidate>();
        foreach (var group in all.GroupBy(o => o.Session, StringComparer.Ordinal))
        {
            var messages = group.SelectMany(messagesOf).GroupBy(m => m.Seq).Select(g => g.First()).OrderBy(m => m.Seq).ToList();
            var credentials = MessageAnalysis.Credentials(messages, schema);
            credentialsAll.AddRange(credentials);
            findings.AddRange(UndeclaredChecks.Run(messages, config, credentials));
            report[group.Key] = new JsonObject { ["messages"] = messages.Count, ["credentials"] = new JsonArray(credentials.Select(c => (JsonNode?)JsonValue.Create($"{c.Name}（{c.Strength}）")).ToArray()) };
        }

        if (platform.Foundation.HasSession && schema != null)
        {
            findings.AddRange(await PredictableColumnsAsync(platform, config, schema, credentialsAll.Where(c => c.Source == "column").DistinctBy(c => c.Name).ToList(), cancellationToken).ConfigureAwait(false));
            findings.AddRange(await StructureAsync(platform, schema, cancellationToken).ConfigureAwait(false));
        }

        report["findings"] = findings.Count;
        report["pending"] = findings.Count(f => f.IsPendingDeclaration);
        run.WriteJson("undeclared-checks.json", report);
        return findings;
    }

    /// <summary>DB の列の資格情報の候補を、予測できる秘密の検査にかける。security.yaml の state_keys にあれば不具合、なければ宣言待ち。</summary>
    private static async Task<IReadOnlyList<Finding>> PredictableColumnsAsync(IPlatform platform, ConfigSet config, DbSchema schema, IReadOnlyList<CredentialCandidate> candidates, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        foreach (var candidate in candidates)
        {
            var table = schema.Table(candidate.Table ?? string.Empty);
            if (table == null || candidate.Column == null)
            {
                continue;
            }

            var rows = await platform.Foundation.QueryAsync($"SELECT {DbSchema.Quote(table.RowKey)}, {DbSchema.Quote(candidate.Column)} FROM {DbSchema.Quote(table.Name)} WHERE {DbSchema.Quote(candidate.Column)} IS NOT NULL", cancellationToken).ConfigureAwait(false);
            var pairs = (rows["rows"] as JsonArray ?? []).OfType<JsonArray>().Select(r => (Entity: r[0]?.ToString() ?? string.Empty, Value: r.Count > 1 ? r[1]?.ToString() : null)).Where(p => p.Value != null).ToList();
            if (pairs.Count < 2)
            {
                continue;
            }

            var declared = config.Security?.SecretStateKeys.Any(k => config.State.Keys.TryGetValue(k, out var key) && key.Source is SqlSource sql && sql.Sql.Contains(candidate.Column, StringComparison.Ordinal) && sql.Sql.Contains(table.Name, StringComparison.Ordinal)) == true;
            var analysis = TokenAnalysis.Analyze(pairs.Select(p => p.Value ?? string.Empty).ToList(), pairs.Select(p => p.Entity).ToList());
            foreach (var problem in analysis.Problems)
            {
                findings.Add(Finding.Create(UndeclaredChecks.Judge, "predictable_secret", Severity.Critical, 1, "seat_hijack",
                    $"資格情報の候補 {candidate.Name}（DB の列の名前が資格情報らしい）が推測できる疑い：{problem}{(declared ? string.Empty : "（秘密の値の宣言がないので、宣言待ち）")}",
                    $"値 {pairs.Count} 件を比べた（値そのものは残さない）", [], candidate.Name + ":" + problem[..Math.Min(20, problem.Length)]) with { PendingDeclaration = declared ? null : "security " + candidate.Name });
            }
        }

        return findings;
    }

    /// <summary>構造から決まる不変条件：外部キーの整合と、連番の欠け（候補。段階2）。</summary>
    private static async Task<IReadOnlyList<Finding>> StructureAsync(IPlatform platform, DbSchema schema, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        foreach (var table in schema.Tables.Where(t => !DbSchema.IsInternal(t.Name)))
        {
            foreach (var fk in table.ForeignKeys)
            {
                var to = DbSchema.Quote(string.IsNullOrEmpty(fk.To) ? "rowid" : fk.To);
                var sql = $"SELECT COUNT(*) FROM {DbSchema.Quote(table.Name)} x LEFT JOIN {DbSchema.Quote(fk.Table)} y ON x.{DbSchema.Quote(fk.Column)} = y.{to} WHERE x.{DbSchema.Quote(fk.Column)} IS NOT NULL AND y.{to} IS NULL";
                if (await CountAsync(platform, sql, cancellationToken).ConfigureAwait(false) is > 0 and var broken)
                {
                    findings.Add(Finding.Create(UndeclaredChecks.Judge, "structure_foreign_key", Severity.High, 2, "integrity", $"{table.Name}.{fk.Column} が指す {fk.Table} の行がありません（{broken} 行。外部キーの整合）", sql, [], $"fk:{table.Name}.{fk.Column}"));
                }
            }
        }

        foreach (var stats in await SequencesAsync(platform, schema, cancellationToken).ConfigureAwait(false))
        {
            if (stats.BrokenGroups > 0)
            {
                findings.Add(Finding.Create(UndeclaredChecks.Judge, "structure_sequence_gap", Severity.High, 2, "progress", $"{stats.Table}.{stats.Column} が {stats.GroupColumn} ごとの連番になっていない組があります（{stats.Groups} 組のうち {stats.BrokenGroups} 組）", null, [], $"seq:{stats.Table}.{stats.Column}"));
            }
        }

        return findings;
    }

    /// <summary>列ごとの空の数（NOT NULL の実態。下書きが使う）。</summary>
    public static async Task<IReadOnlyList<ColumnStats>> ColumnsAsync(IPlatform platform, DbSchema schema, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(schema);
        var result = new List<ColumnStats>();
        foreach (var table in schema.Tables.Where(t => !DbSchema.IsInternal(t.Name)))
        {
            var rows = await CountAsync(platform, $"SELECT COUNT(*) FROM {DbSchema.Quote(table.Name)}", cancellationToken).ConfigureAwait(false);
            foreach (var column in table.Columns.Where(c => c.PrimaryKey == 0))
            {
                var nulls = await CountAsync(platform, $"SELECT COUNT(*) FROM {DbSchema.Quote(table.Name)} WHERE {DbSchema.Quote(column.Name)} IS NULL", cancellationToken).ConfigureAwait(false);
                result.Add(new ColumnStats(table.Name, column.Name, rows, nulls));
            }
        }

        return result;
    }

    /// <summary>連番の候補（名前が番号らしい整数の列を、外部キーの列ごとに並べたもの）と、欠けのある組の数。</summary>
    public static async Task<IReadOnlyList<SequenceStats>> SequencesAsync(IPlatform platform, DbSchema schema, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(schema);
        var result = new List<SequenceStats>();
        foreach (var table in schema.Tables.Where(t => !DbSchema.IsInternal(t.Name)))
        {
            var group = table.ForeignKeys.Select(f => f.Column).FirstOrDefault()
                ?? table.Columns.FirstOrDefault(c => c.PrimaryKey == 0 && (c.Name.EndsWith("Id", StringComparison.Ordinal) || c.Name.EndsWith("_id", StringComparison.OrdinalIgnoreCase)))?.Name;
            if (group == null)
            {
                continue;
            }

            foreach (var column in table.Columns.Where(c => c.PrimaryKey == 0 && c.Name != group && c.Type.Contains("INT", StringComparison.OrdinalIgnoreCase)))
            {
                var lower = column.Name.ToLowerInvariant();
                if (!SequenceSuffixes.Any(s => lower.EndsWith(s, StringComparison.Ordinal)))
                {
                    continue;
                }

                var c = DbSchema.Quote(column.Name);
                var g = DbSchema.Quote(group);
                var t = DbSchema.Quote(table.Name);
                var groups = await CountAsync(platform, $"SELECT COUNT(DISTINCT {g}) FROM {t}", cancellationToken).ConfigureAwait(false);
                var broken = await CountAsync(platform, $"SELECT COUNT(*) FROM (SELECT {g} FROM {t} GROUP BY {g} HAVING COUNT(*) <> MAX({c}) - MIN({c}) + 1 OR COUNT(DISTINCT {c}) <> COUNT(*))", cancellationToken).ConfigureAwait(false);
                result.Add(new SequenceStats(table.Name, column.Name, group, groups, broken));
            }
        }

        return result;
    }

    private static async Task<long> CountAsync(IPlatform platform, string sql, CancellationToken cancellationToken)
    {
        var result = await platform.Foundation.QueryAsync(sql, cancellationToken).ConfigureAwait(false);
        var value = (result["rows"] as JsonArray)?.OfType<JsonArray>().FirstOrDefault()?[0];
        return value is JsonValue v && v.TryGetValue<long>(out var n) ? n : long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }
}
