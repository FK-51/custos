using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Custos.Agent.Proxy;

/// <summary>
/// 異常の注入の規則（設計書 第13.3節、第19.4節）。管理側が control/rules.json に書き、プロキシが読み直す。
/// 管理側からプロキシへの一方向の指示で、利用者側からは書けない（control は読み取り専用でマウントする）。
/// MessageRegex と Split はメッセージ単位の規則：WebSocket のテキストのメッセージと、プロトコルの経路の HTTP の本文を Split で分け、
/// 分けたものごとに MessageRegex で当てる（プロキシはプロトコルを読み解かない。形はドライバが作る）。
/// </summary>
public sealed record ProxyRule(
    string Name,
    string Action,
    string? PathPrefix,
    string? Method,
    string? Dir,
    Regex? MessageRegex,
    string? Split,
    string? ContentType,
    int DelayMs,
    int Status,
    string? Css,
    double Probability);

/// <summary>規則の一式。</summary>
public sealed record ProxyRuleSet(int Version, IReadOnlyList<ProxyRule> Rules, string? DropAllToken)
{
    /// <summary>規則なし。</summary>
    public static readonly ProxyRuleSet Empty = new(0, [], null);

    /// <summary>JSON から読む。</summary>
    public static ProxyRuleSet Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("rules.json はオブジェクトにしてください");
        var rules = new List<ProxyRule>();
        if (root["rules"] is JsonArray array)
        {
            foreach (var item in array.OfType<JsonObject>())
            {
                var match = item["match"] as JsonObject ?? [];
                if (Str(match, "event") != null && Str(match, "message_regex") == null)
                {
                    // プロトコルのイベント名の規則は、ドライバが message_regex に直してから書く（プロキシは読み解かない）。直していなければ当てない
                    continue;
                }

                var pattern = Str(match, "message_regex");
                rules.Add(new ProxyRule(
                    Str(item, "name") ?? "rule",
                    Str(item, "action") ?? "none",
                    Str(match, "path_prefix"),
                    Str(match, "method"),
                    Str(match, "dir"),
                    pattern == null ? null : new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)),
                    Str(match, "split"),
                    Str(match, "content_type"),
                    (int)Num(item, "ms", 0),
                    (int)Num(item, "status", 500),
                    Str(item, "css"),
                    Num(item, "probability", 1.0)));
            }
        }

        return new ProxyRuleSet((int)Num(root, "version", 0), rules, Str(root, "drop_all_token"));
    }

    private static string? Str(JsonObject obj, string name) =>
        obj[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double Num(JsonObject obj, string name, double fallback) =>
        obj[name] is JsonValue v && v.TryGetValue<double>(out var d) ? d : fallback;

    /// <summary>HTTP の要求に当てはまる規則。</summary>
    public IEnumerable<ProxyRule> ForRequest(string method, string path) =>
        Rules.Where(r => r.MessageRegex == null
            && r.Dir is null or "c2s"
            && (r.PathPrefix == null || path.StartsWith(r.PathPrefix, StringComparison.Ordinal))
            && (r.Method == null || string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase)));

    /// <summary>HTTP の応答に当てはまる規則。</summary>
    public IEnumerable<ProxyRule> ForResponse(string method, string path, string? contentType) =>
        Rules.Where(r => r.MessageRegex == null
            && r.Dir is "s2c"
            && (r.PathPrefix == null || path.StartsWith(r.PathPrefix, StringComparison.Ordinal))
            && (r.Method == null || string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase))
            && (r.ContentType == null || (contentType ?? string.Empty).Contains(r.ContentType, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// メッセージ単位の規則の当たり：本文（またはメッセージ）を区切りの文字で分けたものの順に、当てはまる規則を1回ずつ返す
    /// （分けたものが2つ当たれば、同じ規則を2回返す。いままでのイベントごとの当て方と同じ）。
    /// </summary>
    public IEnumerable<ProxyRule> ForMessages(string dir, string text)
    {
        var messageRules = Rules.Where(r => r.MessageRegex != null && (r.Dir == null || r.Dir == dir)).ToList();
        if (messageRules.Count == 0)
        {
            yield break;
        }

        foreach (var split in messageRules.Select(r => r.Split).Distinct(StringComparer.Ordinal))
        {
            var segments = string.IsNullOrEmpty(split) ? [text] : text.Split(split);
            foreach (var segment in segments)
            {
                foreach (var rule in messageRules.Where(r => r.Split == split))
                {
                    bool matched;
                    try
                    {
                        matched = rule.MessageRegex?.IsMatch(segment) == true;
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        matched = false;
                    }

                    if (matched)
                    {
                        yield return rule;
                    }
                }
            }
        }
    }
}

/// <summary>規則のファイルを見張って読み直す。</summary>
public sealed class RuleWatcher : IDisposable
{
    private readonly string _path;
    private readonly Timer _timer;
    private string? _lastText;
    private volatile ProxyRuleSet _current = ProxyRuleSet.Empty;

    /// <summary>規則のファイルを指定して作る。</summary>
    public RuleWatcher(string path)
    {
        _path = path;
        Reload();
        _timer = new Timer(_ => Reload(), null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
    }

    /// <summary>今の規則。</summary>
    public ProxyRuleSet Current => _current;

    /// <summary>規則が変わったときに呼ばれる。</summary>
    public event EventHandler<ProxyRuleSet>? Changed;

    private void Reload()
    {
        try
        {
            if (!File.Exists(_path))
            {
                if (_current.Version != 0 || _current.Rules.Count > 0)
                {
                    _current = ProxyRuleSet.Empty;
                    Changed?.Invoke(this, _current);
                }

                return;
            }

            // 更新時刻ではなく中身で比べる（ホストから共有したファイルは、コンテナの中で更新時刻が古いまま見えることがある）
            var text = File.ReadAllText(_path);
            if (text == _lastText)
            {
                return;
            }

            _lastText = text;
            var rules = ProxyRuleSet.Parse(text);
            _current = rules;
            Changed?.Invoke(this, rules);
            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rules reloaded: version={rules.Version} count={rules.Rules.Count}"));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("rules reload failed: " + e.Message);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _timer.Dispose();
}
