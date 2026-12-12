using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Util;

namespace Custos.Core.Onboarding;

/// <summary>
/// 観測（custos observe。設計書 第24.10節）。記録は段階0の記録と同じ形式（&lt;data&gt;/records/&lt;session&gt;/events.jsonl）で、
/// 観測の範囲（FromSeq から ToSeq まで）と動かし方を、&lt;data&gt;/observations/&lt;id&gt;/observation.json に残す。
/// Driver は human（人間が遊ぶ）、clicker（機械的に押す）、ai（設定作成役が遊ぶ）。
/// </summary>
public sealed record Observation(
    string Id,
    string Driver,
    long? Seed,
    string Session,
    string RecordsDir,
    long FromSeq,
    long ToSeq,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    int Actions,
    string? Note,
    string? Range = null)
{
    /// <summary>Range の値：FromSeq と ToSeq が、基盤の生の通信の記録の通し番号（両端を含む）。null なら、いままでの記録（events.jsonl）の行の番号。</summary>
    public const string RawRange = "raw";

    /// <summary>観測の置き場所。</summary>
    public static string Root(string dataDir) => Path.Combine(dataDir, "observations");

    /// <summary>新しい ID（時刻と動かし方）。</summary>
    public static string NewId(string driver) => "obs-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + driver;

    /// <summary>書く。</summary>
    public void Save(string dataDir)
    {
        var dir = Path.Combine(Root(dataDir), Id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "observation.json"), Json.Serialize(this));
    }

    /// <summary>すべて読む（古い順）。</summary>
    public static IReadOnlyList<Observation> LoadAll(string dataDir)
    {
        var root = Root(dataDir);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var list = new List<Observation>();
        foreach (var file in Directory.GetDirectories(root).Order(StringComparer.Ordinal).Select(d => Path.Combine(d, "observation.json")).Where(File.Exists))
        {
            if (Json.Deserialize<Observation>(File.ReadAllText(file)) is { } observation)
            {
                list.Add(observation);
            }
        }

        return list;
    }
}

/// <summary>観測の要約（イベントの種類ごとの数、接続の数、対局の始まりと終わりの数の推定）。</summary>
public static class ObservationSummary
{
    private static readonly string[] StartWords = ["start", "begin", "gamestart", "matchstart"];
    private static readonly string[] EndWords = ["end", "finish", "result", "over", "winner", "gameover"];

    /// <summary>
    /// 記録（RecordEntry を JSON にしたもの）から要約を作る。対局の始まりと終わりは、s2c のイベントの名前から推定する
    /// （start、finish、result などを含むもの。名前の決まりがないアプリでは数えられない）。
    /// </summary>
    public static string Summarize(IEnumerable<(string Dir, string? Event, string? Sid, string Kind)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var counts = new Dictionary<(string, string), int>();
        var sids = new HashSet<string>(StringComparer.Ordinal);
        var starts = 0;
        var ends = 0;
        foreach (var (dir, name, sid, kind) in entries)
        {
            if (sid != null)
            {
                sids.Add(sid);
            }

            if (kind != "eio" || name == null)
            {
                continue;
            }

            counts[(dir, name)] = counts.GetValueOrDefault((dir, name)) + 1;
            if (dir == "s2c")
            {
                var lower = name.ToLowerInvariant();
                if (StartWords.Any(w => lower.Contains(w, StringComparison.Ordinal)))
                {
                    starts++;
                }
                else if (EndWords.Any(w => lower.Contains(w, StringComparison.Ordinal)))
                {
                    ends++;
                }
            }
        }

        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"接続（Engine.IO のセッション）：{sids.Count}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"対局の始まり（推定）：{starts}、終わり（推定）：{ends}（s2c のイベントの名前から数えた）");
        builder.AppendLine("| 向き | イベント | 数 |");
        builder.AppendLine("|---|---|---|");
        foreach (var ((dir, name), count) in counts.OrderBy(c => c.Key.Item1, StringComparer.Ordinal).ThenByDescending(c => c.Value))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| {dir} | {name} | {count} |");
        }

        return builder.ToString();
    }
}

/// <summary>
/// 機械的に押す観測の、次の操作の選び方（設計書 第24.10節）。乱数の種から決まる順で選ぶので、同じ種なら同じ操作を繰り返せる。
/// 入力欄が空なら、決まった一覧のダミーの文字を入れてから押す。アプリの外へ移る操作は候補から外す（画面の側で外している）。
/// </summary>
public sealed class ClickerPolicy
{
    /// <summary>入力欄に入れるダミーの文字（実データを使わない。段階0の指示書 制約7）。</summary>
    public static readonly IReadOnlyList<string> DummyTexts = ["alice", "bob", "room1", "test", "hello", "123", "carol", "x"];

    private readonly Random _random;

    /// <summary>作る。</summary>
    public ClickerPolicy(long seed)
    {
        _random = new Random(unchecked((int)seed));
    }

    /// <summary>画面の候補。Kind は button、link、input、select。Filled は入力欄に値があるか。</summary>
    public sealed record Candidate(string Selector, string Kind, string Text, bool Filled);

    /// <summary>選んだ操作。Value は入力の値（押すときは null）。</summary>
    public sealed record Action(string Kind, string Selector, string? Value, string Text);

    /// <summary>次の操作を選ぶ。候補がなければ null。</summary>
    public Action? Next(IReadOnlyList<Candidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var empty = candidates.Where(c => c.Kind == "input" && !c.Filled).ToList();
        if (empty.Count > 0)
        {
            var input = empty[_random.Next(empty.Count)];
            return new Action("fill", input.Selector, DummyTexts[_random.Next(DummyTexts.Count)], input.Text);
        }

        var clickable = candidates.Where(c => c.Kind is "button" or "link").ToList();
        if (clickable.Count == 0)
        {
            return null;
        }

        var target = clickable[_random.Next(clickable.Count)];
        return new Action("click", target.Selector, null, target.Text);
    }

    /// <summary>
    /// 画面で、見えていて押せる要素を集める JavaScript（DOM は変えない。目印の属性も付けない。制約5）。
    /// 返り値は [{selector, kind, text, filled}]。同じ origin の外へ移るリンク、target=_blank、download は外す。
    /// </summary>
    public const string CandidatesScript = """
        (() => {
          const visible = (el) => { const r = el.getBoundingClientRect(); const s = getComputedStyle(el);
            return r.width > 0 && r.height > 0 && s.visibility !== 'hidden' && s.display !== 'none' && !el.disabled; };
          const path = (el) => { const parts = []; let n = el;
            while (n && n.nodeType === 1 && n !== document.body) { let i = 1, s = n;
              while ((s = s.previousElementSibling)) { if (s.tagName === n.tagName) i++; }
              parts.unshift(n.tagName.toLowerCase() + ':nth-of-type(' + i + ')'); n = n.parentElement; }
            return 'body > ' + parts.join(' > '); };
          const out = [];
          for (const el of document.querySelectorAll('button, a[href], input, textarea, select, [role=button], [onclick]')) {
            if (!visible(el)) continue;
            const tag = el.tagName.toLowerCase();
            let kind = 'button';
            if (tag === 'a') {
              const url = new URL(el.getAttribute('href'), location.href);
              if (url.origin !== location.origin || el.target === '_blank' || el.hasAttribute('download')) continue;
              kind = 'link';
            } else if (tag === 'input' || tag === 'textarea') {
              const type = (el.getAttribute('type') || 'text').toLowerCase();
              if (['submit', 'button'].includes(type)) kind = 'button';
              else if (['text', 'search', 'email', 'number', 'tel', 'url', ''].includes(type) || tag === 'textarea') kind = 'input';
              else continue;
            } else if (tag === 'select') continue;
            out.push({ selector: path(el), kind, text: (el.innerText || el.value || el.getAttribute('aria-label') || '').trim().slice(0, 40), filled: kind === 'input' ? el.value.length > 0 : false });
          }
          return out;
        })()
        """;

    /// <summary>JSON の候補を読む。</summary>
    public static IReadOnlyList<Candidate> Parse(JsonNode? node) =>
        (node as JsonArray ?? []).OfType<JsonObject>()
            .Select(o => new Candidate(o["selector"]?.ToString() ?? string.Empty, o["kind"]?.ToString() ?? "button", o["text"]?.ToString() ?? string.Empty, o["filled"]?.GetValue<bool>() ?? false))
            .Where(c => c.Selector.Length > 0).ToList();
}
