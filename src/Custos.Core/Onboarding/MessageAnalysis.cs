using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Custos.Core.Util;

namespace Custos.Core.Onboarding;

/// <summary>
/// 資格情報の候補（設計書 第24.11節）。Strength は echo（受け取った本人が、別の接続から後で送り返した＝再接続などに使う値）か、
/// name（路や DB の列の名前が資格情報らしい。弱い候補）。Path は「イベント 路」か「表.列」。
/// 送り返しで推定した候補は宣言と同じに扱い、予測できるときや越境したときは不具合とする。名前だけの候補への指摘は「宣言待ち」。
/// </summary>
public sealed record CredentialCandidate(string Source, string Name, string? Event, string? Path, string? Table, string? Column, string Strength, IReadOnlyList<long> Evidence);

/// <summary>受け手ごとの値の比べ方の結果（同じ時点で複数の受け手に送られたものを組にして比べる）。</summary>
/// <param name="Path">路（JSONPath）。</param>
/// <param name="Differs">受け手の間で値が違ったことがあるか（「本人だけ」の候補）。</param>
/// <param name="Same">受け手の間で値が同じだったことがあるか（「全員」の候補）。</param>
/// <param name="Events">その路が現れたイベント。</param>
/// <param name="Evidence">証拠の seq。</param>
public sealed record PathComparison(string Path, bool Differs, bool Same, IReadOnlyList<string> Events, IReadOnlyList<long> Evidence);

/// <summary>
/// 交差（設計書 第24.11節）：受け手ごとに値が違う路 From で、ある受け手に送られた値が、同じ時点で別の受け手の別の路 To に同じ形で現れた組。
/// 相手の手札が、自分の「相手の手札」の路に入っている、など。
/// </summary>
public sealed record Crossing(string From, string To, string FromEvent, string ToEvent, long FromSeq, long ToSeq);

/// <summary>観測した通信の分析（下書きと、宣言なしで回る検査で同じ部品を使う。作業指示書 タスク7の1）。</summary>
public static partial class MessageAnalysis
{
    /// <summary>
    /// 交差に数えない小さな値のしきい値（初めの値）。文字列は 8 文字未満、配列は要素が 2 個未満、数と真偽値は数えない。
    /// 根拠：カードの番号や手番の数のように、値が小さいと別の受け手に偶然同じ値が現れるため（設計書 第24.11節「限界」）。
    /// </summary>
    public const int MinStringLength = 8;

    /// <summary>交差に数える配列の要素の数の下限。</summary>
    public const int MinArrayLength = 2;

    /// <summary>同じ時点とみなす時間の幅。</summary>
    public static readonly TimeSpan GroupWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>資格情報らしい名前か。</summary>
    public static bool CredentialLikeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var last = name.Split('.', '[', ']', ' ').LastOrDefault(s => s.Length > 0) ?? name;
        return CredentialName().IsMatch(last) && !NotCredentialName().IsMatch(last);
    }

    /// <summary>推測しにくい値か（越境の検査の対象。長さと文字の種類）。</summary>
    public static bool HardToGuess(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length < 16)
        {
            return false;
        }

        var kinds = (value.Any(char.IsAsciiLetterLower) ? 1 : 0) + (value.Any(char.IsAsciiLetterUpper) ? 1 : 0) + (value.Any(char.IsAsciiDigit) ? 1 : 0);
        return kinds >= 2 && value.Distinct().Count() >= 8;
    }

    /// <summary>交差に数えるだけの大きさがあるか。</summary>
    public static bool Significant(JsonNode value) => value switch
    {
        JsonArray array => array.Count >= MinArrayLength,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length >= MinStringLength,
        _ => false,
    };

    /// <summary>
    /// 資格情報の候補を推定する。schema があれば、名前が資格情報らしい列も候補にする（name）。
    /// echo：ある受け手に送られた値（8文字以上）を、別の接続（別の受け手）が後で送ってきた。
    /// </summary>
    public static IReadOnlyList<CredentialCandidate> Credentials(IReadOnlyList<ObservedMessage> messages, DbSchema? schema)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var result = new Dictionary<string, CredentialCandidate>(StringComparer.Ordinal);

        // 受け取った値（最初の受け手と、どのイベントのどの路か）と、その値を受け取ったことのある受け手
        var received = new Dictionary<string, (string Party, string Event, string Path, long Seq)>(StringComparer.Ordinal);
        var receivers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var (path, value) in message.Values())
            {
                if (value is not JsonValue v || !v.TryGetValue<string>(out var text) || text.Length < MinStringLength)
                {
                    continue;
                }

                var where = $"{message.Event ?? "?"}{(message.Kind == "ack" ? "（ack）" : string.Empty)}";
                if (message.Dir == "s2c")
                {
                    received.TryAdd(text, (message.Party, where, path, message.Seq));
                    if (!receivers.TryGetValue(text, out var set))
                    {
                        receivers[text] = set = new HashSet<string>(StringComparer.Ordinal);
                    }

                    set.Add(message.Party);
                    if (CredentialLikeName(path))
                    {
                        var name = $"{where} {path}";
                        result.TryAdd(name, new CredentialCandidate("path", name, where, path, null, null, "name", [message.Seq]));
                    }
                }
                else if (received.TryGetValue(text, out var origin) && origin.Party != message.Party && receivers[text].Count == 1)
                {
                    // 本人にだけ送られた値を、受け取っていない接続（再接続など）が送ってきた。部屋の ID のように、別の人も受け取った値は数えない
                    var name = $"{origin.Event} {origin.Path}";
                    result[name] = new CredentialCandidate("path", name, origin.Event, origin.Path, null, null, "echo", [origin.Seq, message.Seq]);
                }
            }
        }

        if (schema != null)
        {
            foreach (var table in schema.Tables.Where(t => !DbSchema.IsInternal(t.Name)))
            {
                foreach (var column in table.Columns.Where(c => c.PrimaryKey == 0 && CredentialLikeName(c.Name)))
                {
                    var name = $"{table.Name}.{column.Name}";
                    result.TryAdd(name, new CredentialCandidate("column", name, null, null, table.Name, column.Name, "name", []));
                }
            }
        }

        return result.Values.OrderBy(c => c.Strength == "echo" ? 0 : 1).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>同じ時点で、別々の受け手に送られた s2c のイベントの組（受け手ごとに1件）。</summary>
    public static IReadOnlyList<IReadOnlyList<ObservedMessage>> SimultaneousGroups(IReadOnlyList<ObservedMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var groups = new List<IReadOnlyList<ObservedMessage>>();
        var current = new List<ObservedMessage>();
        foreach (var message in messages.Where(m => m.Dir == "s2c" && m.Kind == "event").OrderBy(m => m.Seq))
        {
            if (current.Count > 0 && (message.At - current[0].At > GroupWindow || current.Any(m => m.Party == message.Party)))
            {
                if (current.Count > 1)
                {
                    groups.Add(current);
                }

                current = [];
            }

            current.Add(message);
        }

        if (current.Count > 1)
        {
            groups.Add(current);
        }

        return groups;
    }

    /// <summary>受け手ごとに値を比べる（路ごと）。値の組（配列）はまとめて比べる。</summary>
    public static IReadOnlyList<PathComparison> ComparePaths(IReadOnlyList<ObservedMessage> messages)
    {
        var table = new Dictionary<string, (bool Differs, bool Same, HashSet<string> Events, List<long> Seqs)>(StringComparer.Ordinal);
        foreach (var group in SimultaneousGroups(messages))
        {
            var byPath = new Dictionary<string, List<(ObservedMessage Message, string Value)>>(StringComparer.Ordinal);
            foreach (var message in group)
            {
                foreach (var (path, value) in Leaves(message))
                {
                    if (!byPath.TryGetValue(path, out var list))
                    {
                        byPath[path] = list = [];
                    }

                    list.Add((message, Json.Canonical(value)));
                }
            }

            foreach (var (path, values) in byPath.Where(p => p.Value.Count > 1))
            {
                if (!table.TryGetValue(path, out var entry))
                {
                    entry = (false, false, new HashSet<string>(StringComparer.Ordinal), []);
                }

                var differs = values.Select(v => v.Value).Distinct(StringComparer.Ordinal).Count() > 1;
                entry = (entry.Differs || differs, entry.Same || !differs, entry.Events, entry.Seqs);
                foreach (var (message, _) in values)
                {
                    entry.Events.Add(message.Event ?? "?");
                    if (entry.Seqs.Count < 6)
                    {
                        entry.Seqs.Add(message.Seq);
                    }
                }

                table[path] = entry;
            }
        }

        return table.Select(t => new PathComparison(t.Key, t.Value.Differs, t.Value.Same, t.Value.Events.Order(StringComparer.Ordinal).ToList(), t.Value.Seqs)).OrderBy(p => p.Path, StringComparer.Ordinal).ToList();
    }

    /// <summary>交差を探す（受け手ごとに値が違う路の値が、同じ時点の別の受け手の別の路に現れた組）。</summary>
    public static IReadOnlyList<Crossing> Crossings(IReadOnlyList<ObservedMessage> messages)
    {
        var differing = ComparePaths(messages).Where(p => p.Differs).Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<(string, string), Crossing>();
        foreach (var group in SimultaneousGroups(messages))
        {
            foreach (var a in group)
            {
                foreach (var (fromPath, fromValue) in Leaves(a).Where(l => differing.Contains(l.Path) && Significant(l.Value)))
                {
                    var canonical = Json.Canonical(fromValue);
                    foreach (var b in group.Where(m => m.Party != a.Party))
                    {
                        foreach (var (toPath, toValue) in Leaves(b))
                        {
                            if (toPath != fromPath && Json.Canonical(toValue) == canonical)
                            {
                                found.TryAdd((fromPath, toPath), new Crossing(fromPath, toPath, a.Event ?? "?", b.Event ?? "?", a.Seq, b.Seq));
                            }
                        }
                    }
                }
            }
        }

        return found.Values.OrderBy(c => c.From, StringComparer.Ordinal).ThenBy(c => c.To, StringComparer.Ordinal).ToList();
    }

    /// <summary>比べる値：葉と、文字列と数だけの配列（その要素の [*] は除く）。引数が1つのオブジェクトのときだけ。</summary>
    public static IEnumerable<(string Path, JsonNode Value)> Leaves(ObservedMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Payload.Count != 1 || message.Payload[0] is not JsonObject)
        {
            yield break;
        }

        var arrays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, value) in message.Values())
        {
            if (value is JsonArray)
            {
                arrays.Add(path);
                yield return (path, value);
                continue;
            }

            if (arrays.Any(a => path.StartsWith(a + "[*]", StringComparison.Ordinal)))
            {
                continue;
            }

            yield return (path, value);
        }
    }

    /// <summary>証拠の書き方（seq の一覧）。</summary>
    public static IReadOnlyList<string> Seqs(IEnumerable<long> seqs) => seqs.Distinct().Order().Take(6).Select(s => "seq:" + s.ToString(CultureInfo.InvariantCulture)).ToList();

    [GeneratedRegex("(?i)(token|secret|session|passw|passwd|password|apikey|api_key|credential|auth)")]
    private static partial Regex CredentialName();

    [GeneratedRegex("(?i)(author|authority|^session_?id$|^sessionid$|^gamesessionid$|count|expire|expires|_at$|at$)")]
    private static partial Regex NotCredentialName();
}
