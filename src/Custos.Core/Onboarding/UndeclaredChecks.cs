using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Judging;

namespace Custos.Core.Onboarding;

/// <summary>
/// 宣言なしで回る検査（設計書 第24.11節の表、作業指示書 タスク7）のうち、通信の記録だけで回るもの。
/// 指摘の扱い：送り返しで推定した資格情報の候補への指摘は不具合。名前だけで推定した候補への指摘と、可視性の宣言がない越境と交差は「宣言待ち」。
/// 人間が可視性を宣言した路（「本人だけ」「誰にも見せない」）の交差と越境は不具合。「全員」「参加者」と宣言した路は指摘しない。
/// </summary>
public static class UndeclaredChecks
{
    /// <summary>判定器の名前。</summary>
    public const string Judge = "undeclared_checks";

    /// <summary>通信の記録の検査（予測できる秘密、秘密の越境、受け手ごとの値の交差）。</summary>
    public static IReadOnlyList<Finding> Run(IReadOnlyList<ObservedMessage> messages, ConfigSet config, IReadOnlyList<CredentialCandidate> credentials)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(credentials);
        var findings = new List<Finding>();
        findings.AddRange(PredictableFromMessages(messages, config, credentials));
        findings.AddRange(SecretCrossing(messages, config, credentials));
        findings.AddRange(ValueCrossing(messages, config));
        return findings;
    }

    /// <summary>路（イベントと JSONPath）に当たる状態キー（送られた状態から読むもの）。</summary>
    public static StateKey? KeyFor(ConfigSet config, string? eventName, string path)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.State.Keys.Values.FirstOrDefault(k => k.Source is SocketSource s && s.Path == path && (eventName == null || s.Events.Contains(eventName, StringComparer.Ordinal)));
    }

    /// <summary>
    /// 可視性の判断：Declared は人間が書いたか、Hidden は「本人だけ」か「誰にも見せない」か。宣言待ちの名前（visibility &lt;キーか路&gt;）。
    /// </summary>
    public static (bool Declared, bool Hidden, string Pending) Visibility(ConfigSet config, string? eventName, string path)
    {
        ArgumentNullException.ThrowIfNull(config);
        var key = KeyFor(config, eventName, path);
        if (key == null)
        {
            return (false, true, $"visibility {eventName ?? "?"} {path}");
        }

        var entry = config.Authority.Resolve(key.Name);
        return (entry.VisibilityDeclared, entry.Visibility is Config.Visibility.Owner or Config.Visibility.None, "visibility " + key.Name);
    }

    private static IEnumerable<Finding> PredictableFromMessages(IReadOnlyList<ObservedMessage> messages, ConfigSet config, IReadOnlyList<CredentialCandidate> credentials)
    {
        foreach (var candidate in credentials.Where(c => c.Source == "path" && c.Path != null))
        {
            var values = messages.Where(m => m.Dir == "s2c" && $"{m.Event}{(m.Kind == "ack" ? "（ack）" : string.Empty)}" == candidate.Event)
                .SelectMany(m => m.Values().Where(v => v.Path == candidate.Path).Select(v => (m.Party, Value: v.Value)))
                .Where(v => v.Value is JsonValue jv && jv.TryGetValue<string>(out _))
                .GroupBy(v => v.Party, StringComparer.Ordinal).Select(g => g.First().Value.ToString()).ToList();
            if (values.Count < 2)
            {
                continue;
            }

            var analysis = TokenAnalysis.Analyze(values);
            foreach (var problem in analysis.Problems)
            {
                var echo = candidate.Strength == "echo";
                yield return Finding.Create(Judge, "predictable_secret", Severity.Critical, 1, "seat_hijack",
                    $"資格情報の候補 {candidate.Name}（{(echo ? "受け取った本人が別の接続から送り返した" : "名前が資格情報らしい")}）が推測できる疑い：{problem}{(echo ? string.Empty : "（宣言待ち）")}",
                    $"値 {values.Count} 件を比べた（値そのものは残さない）", [], candidate.Name + ":" + problem[..Math.Min(20, problem.Length)]) with { PendingDeclaration = echo ? null : "security " + candidate.Name };
            }
        }
    }

    /// <summary>
    /// 秘密の越境：ある利用者にだけ送られた値（資格情報の候補、または推測しにくい値）が、ほかの利用者への通信に現れた。
    /// </summary>
    private static IEnumerable<Finding> SecretCrossing(IReadOnlyList<ObservedMessage> messages, ConfigSet config, IReadOnlyList<CredentialCandidate> credentials)
    {
        var echoPaths = credentials.Where(c => c.Strength == "echo").Select(c => (c.Event, c.Path)).ToHashSet();
        var namePaths = credentials.Where(c => c.Source == "path").Select(c => (c.Event, c.Path)).ToHashSet();
        var firstRecipient = new Dictionary<string, (string Party, string Where, string Path, long Seq)>(StringComparer.Ordinal);
        var sentBy = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages.OrderBy(m => m.Seq))
        {
            var where = $"{message.Event}{(message.Kind == "ack" ? "（ack）" : string.Empty)}";
            foreach (var (path, value) in message.Values())
            {
                if (value is not JsonValue v || !v.TryGetValue<string>(out var text) || text.Length < MessageAnalysis.MinStringLength)
                {
                    continue;
                }

                if (message.Dir == "c2s")
                {
                    if (!sentBy.TryGetValue(text, out var senders))
                    {
                        sentBy[text] = senders = new HashSet<string>(StringComparer.Ordinal);
                    }

                    senders.Add(message.Party);
                    continue;
                }

                if (!firstRecipient.TryGetValue(text, out var first))
                {
                    var credential = echoPaths.Contains((where, path)) || namePaths.Contains((where, path));
                    if (credential || MessageAnalysis.HardToGuess(text))
                    {
                        firstRecipient[text] = (message.Party, where, path, message.Seq);
                    }

                    continue;
                }

                // 送り手が自分で送った値（受け取る前に知っていた値）は越境にしない
                if (first.Party == message.Party || (sentBy.TryGetValue(text, out var known) && known.Contains(message.Party)))
                {
                    continue;
                }

                var isEcho = echoPaths.Contains((first.Where, first.Path));
                var (declared, hidden, pending) = first.Where.EndsWith("（ack）", StringComparison.Ordinal)
                    ? (false, true, $"visibility {first.Where} {first.Path}")
                    : Visibility(config, first.Where, first.Path);
                if (declared && !hidden)
                {
                    continue;
                }

                var location = $"{first.Where} {first.Path} → {where} {path}";
                if (!reported.Add(location))
                {
                    continue;
                }

                var bug = isEcho || (declared && hidden);
                yield return Finding.Create(Judge, "secret_crossing", Severity.Critical, 1, "hidden_info",
                    $"ある利用者にだけ送られた値（{first.Where} の {first.Path}。seq {first.Seq}）が、ほかの利用者への通信（{where} の {path}。seq {message.Seq}）に現れました{(bug ? string.Empty : "（可視性の宣言がないので、宣言待ち）")}",
                    null, [], "crossing:" + location) with { PendingDeclaration = bug ? null : pending };
            }
        }
    }

    /// <summary>受け手ごとの値の交差（相手の手札が、自分の「相手の手札」の路に入っている、など）。</summary>
    private static IEnumerable<Finding> ValueCrossing(IReadOnlyList<ObservedMessage> messages, ConfigSet config)
    {
        foreach (var crossing in MessageAnalysis.Crossings(messages))
        {
            var (declared, hidden, pending) = Visibility(config, crossing.FromEvent, crossing.From);
            if (declared && !hidden)
            {
                continue;
            }

            var bug = declared && hidden;
            yield return Finding.Create(Judge, "value_crossing", Severity.Critical, 1, "hidden_info",
                $"受け手ごとに違う値の路 {crossing.FromEvent} {crossing.From} の値が、同じ時点で別の受け手の {crossing.ToEvent} {crossing.To} に現れました（seq {crossing.FromSeq.ToString(CultureInfo.InvariantCulture)} と {crossing.ToSeq.ToString(CultureInfo.InvariantCulture)}）{(bug ? "。本人だけが見てよい値の漏れ" : "（可視性の宣言がないので、宣言待ち）")}",
                null, [], $"value_crossing:{crossing.From}->{crossing.To}") with { PendingDeclaration = bug ? null : pending };
        }
    }
}
