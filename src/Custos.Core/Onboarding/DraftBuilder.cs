using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Core.Onboarding;

/// <summary>DB の列の実態（NOT NULL の実態と、連番の欠けの数。管理側が SQL で数えたもの）。</summary>
public sealed record ColumnStats(string Table, string Column, long Rows, long Nulls);

/// <summary>連番の候補の列と、外部キーの列ごとの欠けの数（管理側が SQL で数えたもの）。</summary>
public sealed record SequenceStats(string Table, string Column, string GroupColumn, long Groups, long BrokenGroups);

/// <summary>下書きを作る材料。ExistingScenarios は検証用リポジトリの scenarios/ にあるファイル（相対の名前）。</summary>
public sealed record DraftInput(
    IReadOnlyList<ObservedMessage> Messages,
    DbSchema? Schema,
    ConfigSet Config,
    IReadOnlyList<string> Sessions,
    IReadOnlyList<string> ExistingScenarios,
    IReadOnlyList<ColumnStats> Columns,
    IReadOnlyList<SequenceStats> Sequences);

/// <summary>下書きのファイル（検証用リポジトリからの相対の場所と中身）。</summary>
public sealed record DraftFile(string Path, string Content);

/// <summary>下書きの結果。Notes は、書式で表せないので作らなかったものなど（報告する）。</summary>
public sealed record DraftOutput(DraftIndex Index, IReadOnlyList<DraftFile> Files, IReadOnlyList<string> Notes);

/// <summary>
/// 事実の層の下書き（custos draft。設計書 第24.10節の2と表、作業指示書 タスク6）。観測の記録と DB のスキーマから作る。
/// 下書きは &lt;verify-repo&gt;/drafts/ に置き、config/ と scenarios/ には書かない。項目ごとに証拠（記録の seq）と根拠、確かさを付ける。
/// 記録の中の秘密の値は、下書きに写さない（作業指示書 制約8）：値そのものを書くのは、シナリオの中のダミーの値と、型の見本だけ。
/// </summary>
public static class DraftBuilder
{
    /// <summary>作る。</summary>
    public static DraftOutput Build(DraftInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var items = new List<DraftItem>();
        var files = new List<DraftFile>();
        var notes = new List<string>();
        var config = input.Config;
        var messages = input.Messages;
        var existingKeys = config.State.Keys;
        var stateDrafts = new Dictionary<string, DraftItem>(StringComparer.Ordinal);

        // 状態キー：DB のスキーマ（表と列）。config にないものだけ
        var columnKeys = new Dictionary<(string Table, string Column), string>();
        if (input.Schema != null)
        {
            foreach (var table in input.Schema.Tables.Where(t => !DbSchema.IsInternal(t.Name)))
            {
                var per = DbSchema.SnakeCase(table.Name);
                foreach (var column in table.Columns.Where(c => c.Name != table.RowKey))
                {
                    var existing = existingKeys.Values.FirstOrDefault(k => k.Source is SqlSource sql && SelectsColumn(sql.Sql, table.Name, column.Name));
                    var key = existing?.Name ?? per + "." + DbSchema.SnakeCase(column.Name);
                    columnKeys[(table.Name, column.Name)] = key;
                    if (existing != null || existingKeys.ContainsKey(key))
                    {
                        continue;
                    }

                    var sql = $"SELECT {DbSchema.Quote(table.RowKey)}, {DbSchema.Quote(column.Name)} FROM {DbSchema.Quote(table.Name)}";
                    var value = $"{{ type: {DbSchema.StateType(column)}, per: {per}, source: {{ sql: {Quote(sql)} }} }}";
                    var item = Item("state.yaml", "state." + key, value, DraftDirection.Tighten, ["schema"], Certainty.Certain, [$"表 {table.Name} の列 {column.Name}"], $"状態キー {key}（DB の {table.Name}.{column.Name}）");
                    stateDrafts[key] = item;
                }
            }
        }

        // 受け手ごとの値の比べ方と交差
        var comparisons = MessageAnalysis.ComparePaths(messages);
        var crossings = MessageAnalysis.Crossings(messages);
        var crossed = crossings.SelectMany(c => (string[])[c.From, c.To]).ToHashSet(StringComparer.Ordinal);

        // 状態キー：送られた状態（受け手ごとに比べられた路だけ。可視性の宣言の書き先になる）
        var socketKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var comparison in comparisons)
        {
            var existing = existingKeys.Values.FirstOrDefault(k => k.Source is SocketSource s && s.Path == comparison.Path && comparison.Events.All(e => s.Events.Contains(e, StringComparer.Ordinal)));
            if (existing != null)
            {
                socketKeys[comparison.Path] = existing.Name;
                continue;
            }

            var key = "sent." + DbSchema.SnakeCase(comparison.Path.TrimStart('$', '.').Replace("[*]", "_items", StringComparison.Ordinal).Replace('.', '_'));
            if (existingKeys.ContainsKey(key))
            {
                key += "_observed";
            }

            socketKeys[comparison.Path] = key;
            var type = SocketType(messages, comparison.Path);
            var events = string.Join(", ", comparison.Events);
            var value = $"{{ type: {type}, per: player, source: {{ socket: {{ events: [{events}], path: {Quote(comparison.Path)} }} }} }}";
            stateDrafts[key] = Item("state.yaml", "state." + key, value, DraftDirection.Tighten, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(comparison.Evidence), $"状態キー {key}（{events} の {comparison.Path}）");
        }

        // 可視性の候補（設計書 第24.10節の表）。交差した路は「人間が決める」
        var visibilityItems = new List<DraftItem>();
        foreach (var comparison in comparisons)
        {
            var key = socketKeys[comparison.Path];
            if (config.Authority.State.TryGetValue(key, out var declared) && declared.VisibilityDeclared)
            {
                continue;
            }

            var requires = stateDrafts.TryGetValue(key, out var stateItem) ? (IReadOnlyList<string>)[stateItem.Id] : [];
            if (crossed.Contains(comparison.Path))
            {
                var pairs = crossings.Where(c => c.From == comparison.Path || c.To == comparison.Path).Select(c => $"{c.FromEvent} {c.From} → {c.ToEvent} {c.To}（seq {c.FromSeq} と {c.ToSeq}）");
                visibilityItems.Add(Item("authority.yaml", $"state.{key}.visibility", "?", DraftDirection.Loosen, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(comparison.Evidence),
                    $"{key}（{comparison.Path}）の可視性は人間が決める：受け手ごとに違う値が、別の受け手の別の路に現れた（{string.Join("、", pairs)}）。隠すべき値の漏れか、全員に見せる値の視点違いかは、観測からは決まらない", DraftStatus.Decide) with { Requires = requires });
                continue;
            }

            if (comparison.Differs)
            {
                visibilityItems.Add(Item("authority.yaml", $"state.{key}.visibility", "owner", DraftDirection.Neutral, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(comparison.Evidence), $"{key}（{comparison.Path}）は受け手ごとに値が違った：本人だけ（宣言がないときと同じ扱い）") with { Requires = requires });
            }
            else if (comparison.Same)
            {
                visibilityItems.Add(Item("authority.yaml", $"state.{key}.visibility", "all", DraftDirection.Loosen, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(comparison.Evidence), $"{key}（{comparison.Path}）は同じ時点の受け手で値が同じだった：全員（緩める。理由を書いて承認する）") with { Requires = requires });
            }
        }

        // 資格情報の候補（秘密の値の下書き）。DB の列の候補は security.yaml の state_keys に、ack で渡された同じ名前の値は「本人だけ」に
        var credentials = MessageAnalysis.Credentials(messages, input.Schema);
        var secretItems = new List<DraftItem>();
        foreach (var candidate in credentials)
        {
            if (candidate.Table == null || candidate.Column == null || !columnKeys.TryGetValue((candidate.Table, candidate.Column), out var key))
            {
                continue;
            }

            if (config.Security?.SecretStateKeys.Contains(key, StringComparer.Ordinal) == true)
            {
                continue;
            }

            var requires = stateDrafts.TryGetValue(key, out var stateItem) ? (IReadOnlyList<string>)[stateItem.Id] : [];
            var echoed = credentials.FirstOrDefault(c => c.Strength == "echo" && c.Path != null && DbSchema.SnakeCase(LastSegment(c.Path)) == DbSchema.SnakeCase(candidate.Column));
            var basis = echoed != null ? (IReadOnlyList<string>)["schema", "observation"] : ["schema"];
            secretItems.Add(Item("security.yaml", "flags.state_keys[]", key, DraftDirection.Tighten, basis, Certainty.Estimated,
                echoed != null ? MessageAnalysis.Seqs(echoed.Evidence) : [$"列の名前 {candidate.Table}.{candidate.Column}"],
                $"秘密の値の候補 {key}（{(echoed != null ? "受け取った本人が別の接続から送り返した" : "列の名前が資格情報らしい")}）") with { Requires = requires });
            var ack = messages.Where(m => m.Kind == "ack" && m.Dir == "s2c").SelectMany(m => m.Values().Select(v => (m, v.Path))).FirstOrDefault(p => DbSchema.SnakeCase(LastSegment(p.Path)) == DbSchema.SnakeCase(candidate.Column));
            if (ack.m != null && !(config.Authority.State.TryGetValue(key, out var declared) && declared.VisibilityDeclared))
            {
                secretItems.Add(Item("authority.yaml", $"state.{key}.visibility", "owner", DraftDirection.Neutral, ["observation", "schema"], Certainty.Estimated, MessageAnalysis.Seqs([ack.m.Seq]),
                    $"{key} と同じ名前の値が {ack.m.Event} の確認応答（ack）で渡された：受け手は一人なので本人だけ") with { Requires = requires });
            }
        }

        // 入力の一覧（authority.yaml の inputs）
        var inputItems = new List<DraftItem>();
        foreach (var group in messages.Where(m => m.Dir == "c2s" && m.Kind == "event" && m.Event != null).GroupBy(m => m.Event ?? string.Empty, StringComparer.Ordinal))
        {
            var name = "event " + group.Key;
            if (config.Authority.Inputs.ContainsKey(name))
            {
                continue;
            }

            var fields = group.SelectMany(m => m.Payload.Count > 0 && m.Payload[0] is JsonObject o ? o.Select(p => p.Key) : []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            inputItems.Add(Item("authority.yaml", $"inputs.{name}", $"{{ accepts: [{string.Join(", ", fields)}] }}", DraftDirection.Loosen, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(group.Select(m => m.Seq)), $"入力 {group.Key}（観測した引数の項目：{(fields.Count == 0 ? "なし" : string.Join("、", fields))}）"));
        }

        // 送ってよい路（authority.yaml の sent）
        var sentItems = new List<DraftItem>();
        foreach (var group in messages.Where(m => m.Dir == "s2c" && m.Kind == "event" && m.Event != null && m.Payload.Count == 1 && m.Payload[0] is JsonObject).GroupBy(m => m.Event ?? string.Empty, StringComparer.Ordinal))
        {
            config.Authority.Sent.TryGetValue(group.Key, out var declared);
            var paths = new SortedDictionary<string, List<long>>(StringComparer.Ordinal);
            foreach (var message in group)
            {
                foreach (var (path, _) in SentPaths(message))
                {
                    if (!paths.TryGetValue(path, out var seqs))
                    {
                        paths[path] = seqs = [];
                    }

                    seqs.Add(message.Seq);
                }
            }

            foreach (var (path, seqs) in paths)
            {
                if (declared?.Paths.Contains(path, StringComparer.Ordinal) == true)
                {
                    continue;
                }

                var crossedNote = crossed.Contains(path) ? "。この路は交差の組にある（隠すべき値の漏れかもしれない）" : string.Empty;
                sentItems.Add(Item("authority.yaml", $"sent.{group.Key}.paths[]", path, DraftDirection.Loosen, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(seqs), $"{group.Key} で送ってよい路 {path}（観測で実際に送られた{crossedNote}）"));
            }
        }

        // 局面の候補：書式（局面ごとの送り手と許すイベント）で表すには、誰が送ってよいかの判断が要るので、区切りの候補を示すだけ（人間が決める）
        var boundaries = PhaseBoundaries(messages);
        if (boundaries.Count > 0)
        {
            items.Add(Item("authority.yaml", "phases", "?", DraftDirection.Loosen, ["observation"], Certainty.Estimated, MessageAnalysis.Seqs(boundaries.Select(b => b.Seq)),
                "局面の区切りの候補（送られるイベントの種類が切り替わる点）：" + string.Join(" → ", boundaries.Select(b => $"[{b.Event}]")) + "。局面ごとに許す操作は人間が決める", DraftStatus.Decide));
            notes.Add("局面（authority.yaml の phases）は、局面ごとに誰が何を送ってよいかの判断が要るので、区切りの候補だけを「人間が決める」として示した");
        }

        // 構造から決まる不変条件（invariants.yaml）
        var invariantItems = StructuralInvariants(input, config, notes);

        // シナリオ：開始、相手役のボット、ファジングの型、利用者の登録
        var scenarios = new ScenarioDrafts(messages, credentials, notes);
        foreach (var (path, content, summary, evidence) in scenarios.Build(input.ExistingScenarios))
        {
            files.Add(new DraftFile("drafts/" + path, content));
            items.Add(Item(path, "(file)", "drafts/" + path, DraftDirection.Tighten, ["observation"], Certainty.Estimated, evidence, summary));
        }

        items.InsertRange(0, stateDrafts.Values);
        items.AddRange(visibilityItems);
        items.AddRange(secretItems);
        items.AddRange(inputItems);
        items.AddRange(sentItems);
        items.AddRange(invariantItems);

        // drafts/config/：config/ と同じ名前のファイルに、下書きの項目だけを書いたもの（人が読むため）
        foreach (var group in items.Where(i => !i.File.StartsWith("scenarios/", StringComparison.Ordinal)).GroupBy(i => i.File, StringComparer.Ordinal))
        {
            var text = new StringBuilder();
            text.AppendLine(CultureInfo.InvariantCulture, $"# {group.Key} の下書き（custos draft）。config/ としては読まない。取り込みは custos draft accept <ID>。");
            foreach (var item in group)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"# [{item.Id}] {item.Direction.ToString().ToLowerInvariant()} {item.Status.ToString().ToLowerInvariant()}：{item.Summary}");
                text.AppendLine(CultureInfo.InvariantCulture, $"#   {item.Path}: {item.Value}");
            }

            files.Add(new DraftFile("drafts/config/" + group.Key, text.ToString()));
        }

        var index = new DraftIndex(DateTimeOffset.UtcNow, input.Sessions, items);
        return new DraftOutput(index, files, notes);
    }

    private static DraftItem Item(string file, string path, string value, DraftDirection direction, IReadOnlyList<string> basis, string certainty, IReadOnlyList<string> evidence, string summary, DraftStatus status = DraftStatus.Pending) =>
        new(DraftItem.MakeId(file, path, value == "?" ? summary : value), file, path, value, direction, basis, certainty, evidence, status, summary);

    /// <summary>YAML の文字列（フロー形式の中に書ける形）。</summary>
    public static string Quote(string text) => JsonSerializer.Serialize(text, QuoteOptions);

    private static readonly JsonSerializerOptions QuoteOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string LastSegment(string path) => path.Split('.', '[', ']').LastOrDefault(s => s.Length > 0 && s != "*" && !s.StartsWith('$')) ?? path;

    private static bool SelectsColumn(string sql, string table, string column) =>
        sql.Contains(table, StringComparison.OrdinalIgnoreCase) && (sql.Contains(" " + column + " ", StringComparison.Ordinal) || sql.Contains(" " + column + ",", StringComparison.Ordinal) || sql.Contains(", " + column + " ", StringComparison.Ordinal) || sql.Contains("\"" + column + "\"", StringComparison.Ordinal));

    private static string SocketType(IReadOnlyList<ObservedMessage> messages, string path)
    {
        var kinds = messages.Where(m => m.Dir == "s2c").SelectMany(MessageAnalysis.Leaves).Where(l => l.Path == path).Select(l => l.Value switch
        {
            JsonArray => "list",
            JsonValue v when v.TryGetValue<bool>(out _) => "bool",
            JsonValue v when v.TryGetValue<long>(out _) => "int",
            JsonValue v when v.TryGetValue<double>(out _) => "float",
            JsonValue v when v.TryGetValue<string>(out _) => "string",
            _ => "json",
        }).Distinct(StringComparer.Ordinal).ToList();
        return kinds.Count == 1 ? kinds[0] : kinds.Count == 2 && kinds.Contains("int") && kinds.Contains("float") ? "float" : "json";
    }

    /// <summary>送ってよい路の書き方：オブジェクトは葉まで、文字列と数の配列は配列ごと、オブジェクトの配列は [*] の下の葉。</summary>
    private static IEnumerable<(string Path, JsonNode Value)> SentPaths(ObservedMessage message)
    {
        var arrays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, value) in message.Values())
        {
            if (value is JsonArray)
            {
                arrays.Add(path);
                yield return (path, value);
                continue;
            }

            if (arrays.Any(a => path.StartsWith(a + "[*]", StringComparison.Ordinal) && path.Length == a.Length + 3))
            {
                continue;
            }

            yield return (path, value);
        }
    }

    /// <summary>送られたイベントの種類が切り替わる点（初めて送られたイベント）。</summary>
    private static List<(string Event, long Seq)> PhaseBoundaries(IReadOnlyList<ObservedMessage> messages)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(string, long)>();
        foreach (var message in messages.Where(m => m.Dir == "s2c" && m.Kind == "event" && m.Event != null).OrderBy(m => m.Seq))
        {
            if (seen.Add(message.Event ?? string.Empty))
            {
                result.Add((message.Event ?? string.Empty, message.Seq));
            }
        }

        return result;
    }

    private static List<DraftItem> StructuralInvariants(DraftInput input, ConfigSet config, List<string> notes)
    {
        var items = new List<DraftItem>();
        if (input.Schema == null)
        {
            return items;
        }

        var existing = config.Invariants?.Invariants.Select(i => i.Id).ToHashSet(StringComparer.Ordinal) ?? [];
        void Add(string id, string severity, string category, string description, string sql, IReadOnlyList<string> evidence, string summary)
        {
            if (existing.Contains(id))
            {
                return;
            }

            var value = $"{{ id: {id}, severity: {severity}, stage: 1, category: {category}, description: {Quote(description)}, sql: {Quote(sql)} }}";
            items.Add(Item("invariants.yaml", "invariants[]", value, DraftDirection.Tighten, ["schema"], Certainty.Estimated, evidence, summary));
        }

        foreach (var table in input.Schema.Tables.Where(t => !DbSchema.IsInternal(t.Name)))
        {
            var t = DbSchema.Quote(table.Name);
            var rowKey = DbSchema.Quote(table.RowKey);
            foreach (var fk in table.ForeignKeys)
            {
                var id = $"fk_{DbSchema.SnakeCase(table.Name)}_{DbSchema.SnakeCase(fk.Column)}";
                var target = DbSchema.Quote(fk.Table);
                var to = DbSchema.Quote(string.IsNullOrEmpty(fk.To) ? "rowid" : fk.To);
                var column = DbSchema.Quote(fk.Column);
                Add(id, "high", "integrity", $"{table.Name}.{fk.Column} が指す {fk.Table} の行がある（外部キーの整合）",
                    $"SELECT x.{rowKey} FROM {t} x LEFT JOIN {target} y ON x.{column} = y.{to} WHERE x.{column} IS NOT NULL AND y.{to} IS NULL",
                    [$"外部キー {table.Name}.{fk.Column} → {fk.Table}.{fk.To}"], $"不変条件 {id}（外部キーの整合）");
            }
        }

        foreach (var stats in input.Columns.Where(c => c.Rows >= 5 && c.Nulls > 0 && c.Nulls <= Math.Max(1, c.Rows / 100)))
        {
            var table = input.Schema.Table(stats.Table);
            if (table == null)
            {
                continue;
            }

            var id = $"not_null_{DbSchema.SnakeCase(stats.Table)}_{DbSchema.SnakeCase(stats.Column)}";
            Add(id, "medium", "integrity", $"{stats.Table}.{stats.Column} は空にならない（NOT NULL の実態）",
                $"SELECT {DbSchema.Quote(table.RowKey)} FROM {DbSchema.Quote(stats.Table)} WHERE {DbSchema.Quote(stats.Column)} IS NULL",
                [$"{stats.Rows} 行のうち空は {stats.Nulls} 行（例外。不具合の疑い）"], $"不変条件 {id}（{stats.Rows} 行のうち {stats.Nulls} 行だけが空。例外が不具合のことがある）");
        }

        foreach (var stats in input.Columns.Where(c => c.Rows >= 5 && c.Nulls == 0))
        {
            var table = input.Schema.Table(stats.Table);
            var column = table?.Columns.FirstOrDefault(c => c.Name == stats.Column);
            if (table == null || column == null || column.NotNull)
            {
                continue;
            }

            var id = $"not_null_{DbSchema.SnakeCase(stats.Table)}_{DbSchema.SnakeCase(stats.Column)}";
            Add(id, "medium", "integrity", $"{stats.Table}.{stats.Column} は空にならない（NOT NULL の実態）",
                $"SELECT {DbSchema.Quote(table.RowKey)} FROM {DbSchema.Quote(stats.Table)} WHERE {DbSchema.Quote(stats.Column)} IS NULL",
                [$"{stats.Rows} 行で一度も空にならなかった"], $"不変条件 {id}（宣言は NULL を許すが、観測では空にならない）");
        }

        foreach (var stats in input.Sequences.Where(s => s.Groups > 0 && s.BrokenGroups <= Math.Max(1, s.Groups / 10)))
        {
            var id = $"contiguous_{DbSchema.SnakeCase(stats.Table)}_{DbSchema.SnakeCase(stats.Column)}";
            var c = DbSchema.Quote(stats.Column);
            var g = DbSchema.Quote(stats.GroupColumn);
            Add(id, "high", "progress", $"{stats.Table}.{stats.Column} は {stats.GroupColumn} ごとに抜けも重複もない連番",
                $"SELECT {g} FROM {DbSchema.Quote(stats.Table)} GROUP BY {g} HAVING COUNT(*) <> MAX({c}) - MIN({c}) + 1 OR COUNT(DISTINCT {c}) <> COUNT(*)",
                [$"{stats.Groups} 組のうち {stats.BrokenGroups} 組が連番でない（例外。不具合の疑い）"], $"不変条件 {id}（{stats.Groups} 組のうち欠けのある組 {stats.BrokenGroups}。例外が不具合のことがある）");
        }

        if (input.Columns.Count == 0 && input.Sequences.Count == 0)
        {
            notes.Add("DB の値を読めなかったので、NOT NULL の実態と連番の欠けの不変条件は作っていない（起動した環境で custos draft を回すと作る）");
        }

        return items;
    }
}
