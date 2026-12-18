using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Custos.Core.Util;

namespace Custos.Core.Onboarding;

/// <summary>
/// シナリオの下書き（設計書 第24.10節の表：相手役のボット、開始のシナリオ、ファジングの型）。観測した c2s の手順から作る。
/// 名前などの値はダミーに置き換え、部屋の ID など前の返事から決まる値は、参照（{変数}）の形にする。秘密の値はそのまま写さない。
/// </summary>
internal sealed partial class ScenarioDrafts
{
    private static readonly string[] UserNames = ["alice", "bob", "carol", "dave"];

    private readonly IReadOnlyList<ObservedMessage> _messages;
    private readonly IReadOnlyList<CredentialCandidate> _credentials;
    private readonly List<string> _notes;

    public ScenarioDrafts(IReadOnlyList<ObservedMessage> messages, IReadOnlyList<CredentialCandidate> credentials, List<string> notes)
    {
        _messages = messages;
        _credentials = credentials;
        _notes = notes;
    }

    /// <summary>相手役のボットの約束事（bot.yaml の中身）。</summary>
    private sealed record BotProtocol(string ChoiceEvent, string ChoicesPath, string? KindPath, string ReplyEvent, JsonNode ReplyTemplate, IReadOnlyList<(string On, string Reply, JsonNode Template)> Acks, IReadOnlyList<string> EndEvents, IReadOnlyList<long> Evidence);

    /// <summary>作る（既にあるシナリオは作らない）。返り値は（scenarios/ からの相対の場所、中身、説明、証拠）。</summary>
    public IReadOnlyList<(string Path, string Content, string Summary, IReadOnlyList<string> Evidence)> Build(IReadOnlyList<string> existing)
    {
        var result = new List<(string, string, string, IReadOnlyList<string>)>();
        bool Missing(string path) => !existing.Contains(path, StringComparer.Ordinal);
        CollectVariables();
        var bot = Bot();
        var start = Start(bot);
        if (start == null)
        {
            _notes.Add("利用者からの送信（c2s）が観測にないので、シナリオの下書きは作っていない");
            return result;
        }

        if (Missing("two-players-start.yaml"))
        {
            result.Add(("scenarios/two-players-start.yaml", Render("two-players-start", start.Steps("alice", "bob", false)), $"開始のシナリオ（{start.Users} 人の利用者が、対局の最初の選択まで進む手順）", MessageAnalysis.Seqs(start.Evidence)));
        }

        if (bot != null)
        {
            if (Missing("bot.yaml"))
            {
                result.Add(("scenarios/bot.yaml", RenderBot(bot, start.HasRoom), $"相手役のボット（{bot.ChoiceEvent} の {bot.ChoicesPath} から選び、{bot.ReplyEvent} で返す）", MessageAnalysis.Seqs(bot.Evidence)));
            }

            if (Missing("bot-game.yaml"))
            {
                var steps = start.Steps("a{game}", "b{game}", true);
                var users = string.Join(", ", start.UserList.Select((_, i) => Q(i == 0 ? "a{game}" : i == 1 ? "b{game}" : $"u{i}{{game}}")));
                steps.Add($"bot: {{ users: [{users}], policy: random, seed: \"{{seed}}\", until: end, timeout_ms: 300000, stall_ms: 30000, save: bot }}");
                steps.Add("settle: { quiet_ms: 500, optional: true }");
                foreach (var user in start.UserList.Select((_, i) => i == 0 ? "a{game}" : i == 1 ? "b{game}" : $"u{i}{{game}}"))
                {
                    steps.Add($"disconnect: {{ user: {Q(user)} }}");
                }

                result.Add(("scenarios/bot-game.yaml", Render("bot-game", steps, "相手役のボットで1対局を最後まで回す（段階1の bot play）。{game} は対局の番号、{seed} はボットの乱数のシード"), "相手役のボットで1対局を回すシナリオ", MessageAnalysis.Seqs(bot.Evidence)));
            }
        }
        else
        {
            _notes.Add("相手役のボットの組（選択肢の提示と返事）が観測に見つからないので、bot.yaml と bot-game.yaml は作っていない");
        }

        if (Missing("fuzz/context.yaml"))
        {
            var steps = new List<string> { "include: { file: two-players-start.yaml }", "connect: { user: eve }" };
            if (start.Registration is { } registration)
            {
                steps.Add($"emit: {{ user: eve, event: {registration.Event}, args: {registration.Args("eve")}, ack: true }}");
            }

            steps.Add("set: { fuzz_member: alice, fuzz_outsider: eve }");
            result.Add(("scenarios/fuzz/context.yaml", Render("fuzz-context", steps), "ファジングの前提（開始のシナリオと、部屋の外の利用者 eve）", MessageAnalysis.Seqs(start.Evidence)));
        }

        if (Missing("fuzz/templates.yaml"))
        {
            var steps = start.Templates();
            result.Add(("scenarios/fuzz/templates.yaml", Render("templates", steps, "イベントごとの値の見本（観測した引数の型から作った。ファジングが変異させる元）"), $"ファジングの型（{steps.Count} 個のイベント）", MessageAnalysis.Seqs(start.Evidence)));
        }

        if (Missing("security/register.yaml") && start.Registration is { } register)
        {
            var steps = new List<string>
            {
                "connect: { user: \"{user}\" }",
                $"emit: {{ user: \"{{user}}\", event: {register.Event}, args: {register.Args("{name}", literal: true)}, ack: true }}",
                "disconnect: { user: \"{user}\" }",
            };
            result.Add(("scenarios/security/register.yaml", Render("register", steps, "利用者の登録（秘密の値の検査が、何人分も登録して値を比べる。{user} と {name} は検査が入れる）"), $"利用者の登録（{register.Event}。確認応答で秘密の値の候補が返る）", MessageAnalysis.Seqs([register.Seq])));
        }

        return result;
    }

    private static string Render(string name, IReadOnlyList<string> steps, string? comment = null)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# custos draft が観測から作った下書き" + (comment == null ? string.Empty : "：" + comment));
        builder.AppendLine("version: 1");
        builder.AppendLine("name: " + name);
        builder.AppendLine("steps:");
        foreach (var step in steps)
        {
            builder.AppendLine("  - " + step);
        }

        return builder.ToString();
    }

    private static string RenderBot(BotProtocol bot, bool hasRoom)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# custos draft が観測から作った相手役のボットの約束事（選択肢の提示と、その返事の組）");
        builder.AppendLine("version: 1");
        builder.AppendLine("choice_event: " + bot.ChoiceEvent);
        builder.AppendLine("choices_path: " + Q(bot.ChoicesPath));
        if (bot.KindPath != null)
        {
            builder.AppendLine("kind_path: " + Q(bot.KindPath));
        }

        builder.AppendLine("reply_event: " + bot.ReplyEvent);
        builder.AppendLine("reply_template: " + Flow(bot.ReplyTemplate));
        builder.AppendLine(bot.Acks.Count == 0 ? "acks: []" : "acks:");
        foreach (var (on, reply, template) in bot.Acks)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"  - {{ on: {on}, reply_event: {reply}, reply_template: {Flow(template)} }}");
        }

        builder.AppendLine("end_events: [" + string.Join(", ", bot.EndEvents) + "]");
        if (hasRoom)
        {
            builder.AppendLine("room_key: room");
        }

        return builder.ToString();
    }

    /// <summary>
    /// 相手役のボットの組：s2c のイベントのあとに、同じ受け手から c2s のイベントが返り、返した値が直前に送られた配列の中にある組を、
    /// 「選択肢の提示」と「返事」の組にする。中身によらず決まった返事が返る組は、確認の返事（acks）の候補にする。
    /// </summary>
    private BotProtocol? Bot()
    {
        var lastReceived = new Dictionary<string, ObservedMessage>(StringComparer.Ordinal);
        var votes = new Dictionary<(string Choice, string Path, string Reply, string Field), List<(ObservedMessage Prompt, ObservedMessage Reply)>>();
        var followUps = new Dictionary<(string On, string Reply), List<ObservedMessage>>();
        foreach (var message in _messages.OrderBy(m => m.Seq))
        {
            if (message.Dir == "s2c" && message.Kind == "event" && message.Event != null)
            {
                lastReceived[message.Party] = message;
                continue;
            }

            if (message.Dir != "c2s" || message.Kind != "event" || message.Event == null || !lastReceived.TryGetValue(message.Party, out var prompt) || prompt.Event == null)
            {
                continue;
            }

            var matched = false;
            foreach (var (field, value) in TopFields(message))
            {
                foreach (var (path, node) in prompt.Values())
                {
                    if (node is JsonArray array && array.Count > 1 && array.Any(item => item != null && Json.Canonical(item) == Json.Canonical(value)))
                    {
                        var key = (prompt.Event, BotPath(path), message.Event, field);
                        if (!votes.TryGetValue(key, out var list))
                        {
                            votes[key] = list = [];
                        }

                        list.Add((prompt, message));
                        matched = true;
                    }
                }
            }

            if (!matched)
            {
                var key = (prompt.Event, message.Event);
                if (!followUps.TryGetValue(key, out var list))
                {
                    followUps[key] = list = [];
                }

                list.Add(message);
            }
        }

        // 票が同じなら、選択肢らしい名前の路（choices、options など）と、返事の項目が choice らしいものを先にする
        var best = votes.Where(v => v.Value.Count >= 2)
            .OrderByDescending(v => v.Value.Count)
            .ThenByDescending(v => ChoiceName().IsMatch(v.Key.Path) ? 1 : 0)
            .ThenByDescending(v => ChoiceName().IsMatch(v.Key.Field) ? 1 : 0)
            .ThenBy(v => v.Key.Path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (best.Value == null)
        {
            return null;
        }

        var (choiceEvent, choicesPath, replyEvent, choiceField) = best.Key;
        var sample = best.Value[0].Reply;
        var template = Template(sample, (field, _) => field == choiceField ? "{choice}" : null);
        var kind = best.Value[0].Prompt.Payload.Count == 1 && best.Value[0].Prompt.Payload[0] is JsonObject promptObject && promptObject.ContainsKey("kind") ? "$.kind" : null;

        // 中身によらず決まった返事（同じ形の返事が2回以上）を、確認の返事の候補にする
        var acks = new List<(string, string, JsonNode)>();
        foreach (var ((on, reply), list) in followUps.Where(f => f.Value.Count >= 2 && f.Key.On != choiceEvent))
        {
            var shapes = list.Select(m => Json.Canonical(Template(m, (_, _) => null))).Distinct(StringComparer.Ordinal).Count();
            if (shapes == 1)
            {
                acks.Add((on, reply, Template(list[0], (_, _) => null)));
            }
        }

        // 終わりのイベント：利用者ごとの最後の s2c のイベントで、選択肢の提示でないもの
        var ends = _messages.Where(m => m.Dir == "s2c" && m.Kind == "event" && m.Event != null).GroupBy(m => m.Party, StringComparer.Ordinal)
            .Select(g => g.OrderBy(m => m.Seq).Last().Event ?? string.Empty).Where(e => e != choiceEvent).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new BotProtocol(choiceEvent, choicesPath, kind, replyEvent, template, acks, ends, best.Value.Select(v => v.Reply.Seq).Take(6).ToList());
    }

    private static string BotPath(string path) => path.Replace("[*]", "[0]", StringComparison.Ordinal);

    private static IEnumerable<(string Field, JsonNode Value)> TopFields(ObservedMessage message)
    {
        if (message.Payload.Count == 1 && message.Payload[0] is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (value is JsonValue)
                {
                    yield return (key, value);
                }
            }
        }
    }

    private JsonNode Template(ObservedMessage message, Func<string, JsonNode, string?> replace)
    {
        if (message.Payload.Count == 1 && message.Payload[0] is JsonObject obj)
        {
            var copy = new JsonObject();
            foreach (var (key, value) in obj)
            {
                copy[key] = replace(key, value ?? JsonValue.Create(0)) is { } text ? JsonValue.Create(text) : Dummy(key, value, null);
            }

            return copy;
        }

        return new JsonArray(message.Payload.Select(v => Dummy("arg", v, null)).ToArray());
    }

    /// <summary>値をダミーにする（部屋のような前の返事から決まる値は {room}。名前は利用者の名前）。</summary>
    private JsonNode? Dummy(string field, JsonNode? value, string? user)
    {
        switch (value)
        {
            case JsonValue v when v.TryGetValue<string>(out var text):
                if (Variable(text) is { } variable)
                {
                    return JsonValue.Create("{" + variable + "}");
                }

                return JsonValue.Create(NameField().IsMatch(field) ? (user != null ? user + "-{run}" : "fz") : "x");
            case JsonValue v when v.TryGetValue<double>(out _):
                return v.DeepClone();
            case JsonValue v:
                return v.DeepClone();
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, child) in o)
                {
                    copy[key] = Dummy(key, child, user);
                }

                return copy;
            case JsonArray a:
                return new JsonArray(a.Select(item => Dummy(field, item, user)).ToArray());
            default:
                return null;
        }
    }

    /// <summary>前の返事から決まる値なら、その変数の名前。</summary>
    private string? Variable(string text) => _variables.TryGetValue(text, out var variable) ? variable.Name : null;

    private readonly Dictionary<string, (string Name, ObservedMessage Origin, string Path)> _variables = new(StringComparer.Ordinal);

    /// <summary>開始のシナリオ（利用者ごとの手順）。</summary>
    private sealed class StartPlan
    {
        public List<(ObservedMessage Message, int User)> Emits { get; } = [];

        public List<string> UserList { get; } = [];

        public List<long> Evidence { get; } = [];

        public HashSet<string> Saves { get; } = new(StringComparer.Ordinal);

        public bool HasRoom { get; set; }

        public string? ChoiceEvent { get; set; }

        public int Users => UserList.Count;

        public required ScenarioDrafts Owner { get; init; }

        public (string Event, Func<string, bool, string> Args, long Seq)? RegistrationInfo { get; set; }

        public Registration? Registration => RegistrationInfo is { } r ? new Registration(r.Event, (user, literal) => r.Args(user, literal), r.Seq) : null;

        public List<string> Steps(string first, string second, bool game)
        {
            string Name(int i) => i == 0 ? first : i == 1 ? second : game ? $"u{i}{{game}}" : UserNames[Math.Min(i, UserNames.Length - 1)];
            var steps = new List<string>();
            var connected = new HashSet<int>();
            var remembered = new HashSet<int>();
            foreach (var (message, user) in Emits)
            {
                var name = Name(user);
                if (connected.Add(user))
                {
                    steps.Add($"connect: {{ user: {Q(name)} }}");
                }

                foreach (var (variable, origin, path) in Owner.WaitsBefore(message, user))
                {
                    steps.Add($"wait: {{ user: {Q(name)}, event: {origin.Event}, timeout_ms: 10000, save: {{ {variable}: {Q(path)} }} }}");
                }

                var args = Owner.Args(message, name);
                var saves = Owner.SavesFor(message);
                var save = saves.Count == 0 ? string.Empty : ", save: { " + string.Join(", ", saves.Select(s => $"{s.Name}: {Q(s.Path)}")) + " }";
                steps.Add($"emit: {{ user: {Q(name)}, event: {message.Event}, args: {args}{save} }}");
                if (HasRoom && !remembered.Contains(user) && args.Contains("{room}", StringComparison.Ordinal))
                {
                    remembered.Add(user);
                    steps.Add($"remember: {{ user: {Q(name)}, key: room, value: \"{{room}}\" }}");
                }
            }

            if (!game && ChoiceEvent != null)
            {
                steps.Add($"wait: {{ user: {Q(Name(0))}, event: {ChoiceEvent}, timeout_ms: 10000, optional: true }}");
                steps.Add("settle: { quiet_ms: 300 }");
            }

            return steps;
        }

        public List<string> Templates()
        {
            var steps = new List<string>();
            foreach (var group in Owner._messages.Where(m => m.Dir == "c2s" && m.Kind == "event" && m.Event != null).GroupBy(m => m.Event ?? string.Empty, StringComparer.Ordinal))
            {
                steps.Add($"emit: {{ event: {group.Key}, args: {Owner.Args(group.First(), null)} }}");
            }

            return steps;
        }
    }

    /// <summary>利用者の登録（確認応答で資格情報の候補が返る最初の送信）。</summary>
    internal sealed record Registration(string Event, Func<string, bool, string> ArgsFor, long Seq)
    {
        public string Args(string user, bool literal = false) => ArgsFor(user, literal);
    }

    private StartPlan? Start(BotProtocol? bot)
    {
        var c2s = _messages.Where(m => m.Dir == "c2s" && m.Kind == "event" && m.Event != null).OrderBy(m => m.Seq).ToList();
        if (c2s.Count == 0)
        {
            return null;
        }

        // 対局の最初の選択（ボットの返事）の前まで
        var end = bot != null ? c2s.FirstOrDefault(m => m.Event == bot.ReplyEvent)?.Seq ?? long.MaxValue : long.MaxValue;
        var plan = new StartPlan { Owner = this, ChoiceEvent = bot?.ChoiceEvent, HasRoom = _variables.Values.Any(v => v.Name == "room") };
        AddEmits(plan, c2s, end);
        AddRegistration(plan, c2s);
        return plan;
    }

    /// <summary>前の返事から決まる値（受け取った値を、後で送った）を変数にする。</summary>
    private void CollectVariables()
    {
        var received = new Dictionary<string, (ObservedMessage Origin, string Path)>(StringComparer.Ordinal);
        foreach (var message in _messages.OrderBy(m => m.Seq))
        {
            if (message.Dir == "s2c")
            {
                foreach (var (path, value) in message.Values())
                {
                    if (value is JsonValue v && v.TryGetValue<string>(out var text) && text.Length >= 4)
                    {
                        received.TryAdd(text, (message, path));
                    }
                }

                continue;
            }

            foreach (var (_, value) in message.Values())
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var text) && received.TryGetValue(text, out var origin) && !_variables.ContainsKey(text))
                {
                    var segment = origin.Path.Split('.', '[', ']').LastOrDefault(s => s.Length > 0 && s != "*" && !s.StartsWith('$')) ?? "value";
                    var name = segment.Contains("room", StringComparison.OrdinalIgnoreCase) && !_variables.Values.Any(x => x.Name == "room") ? "room" : DbSchema.SnakeCase(segment);
                    while (_variables.Values.Any(x => x.Name == name))
                    {
                        name += "_2";
                    }

                    _variables[text] = (name, origin.Origin, ArgsPath(origin.Origin, origin.Path));
                }
            }
        }

    }

    private static void AddEmits(StartPlan plan, IReadOnlyList<ObservedMessage> c2s, long end)
    {
        var parties = new List<string>();
        foreach (var message in c2s.Where(m => m.Seq < end).Take(40))
        {
            var index = parties.IndexOf(message.Party);
            if (index < 0)
            {
                parties.Add(message.Party);
                index = parties.Count - 1;
                plan.UserList.Add(UserNames[Math.Min(index, UserNames.Length - 1)]);
            }

            plan.Emits.Add((message, index));
            plan.Evidence.Add(message.Seq);
        }

    }

    /// <summary>利用者の登録：資格情報の候補が、確認応答で返った最初の送信。</summary>
    private void AddRegistration(StartPlan plan, IReadOnlyList<ObservedMessage> c2s)
    {
        var credentialNames = _credentials.Select(c => DbSchema.SnakeCase(c.Column ?? c.Path?.Split('.').Last() ?? string.Empty)).ToHashSet(StringComparer.Ordinal);
        var ack = _messages.Where(m => m.Kind == "ack" && m.Dir == "s2c" && m.Event != null)
            .FirstOrDefault(m => m.Values().Any(v => credentialNames.Contains(DbSchema.SnakeCase(v.Path.Split('.').Last()))));
        if (ack != null && c2s.LastOrDefault(m => m.Party == ack.Party && m.Event == ack.Event && m.Seq < ack.Seq) is { } request)
        {
            plan.RegistrationInfo = (request.Event ?? string.Empty, (user, literal) => literal ? ArgsLiteral(request, user) : Args(request, user), request.Seq);
        }
    }

    /// <summary>その送信の前に、待って値を保存する必要があるもの（s2c のイベントで受け取った値）。</summary>
    private IEnumerable<(string Name, ObservedMessage Origin, string Path)> WaitsBefore(ObservedMessage message, int user)
    {
        foreach (var (_, value) in message.Values())
        {
            if (value is JsonValue v && v.TryGetValue<string>(out var text) && _variables.TryGetValue(text, out var variable) && variable.Origin.Kind == "event" && _waited.Add(variable.Name))
            {
                yield return variable;
            }
        }
    }

    private readonly HashSet<string> _waited = new(StringComparer.Ordinal);

    /// <summary>その送信の確認応答から保存する変数。</summary>
    private List<(string Name, string Path)> SavesFor(ObservedMessage message)
    {
        var result = new List<(string, string)>();
        foreach (var (name, origin, path) in _variables.Values)
        {
            if (origin.Kind == "ack" && origin.Party == message.Party && origin.Event == message.Event && origin.Seq > message.Seq && !_messages.Any(m => m.Party == message.Party && m.Dir == "c2s" && m.Event == message.Event && m.Seq > message.Seq && m.Seq < origin.Seq))
            {
                result.Add((name, path));
            }
        }

        return result;
    }

    /// <summary>送信の引数（YAML のフロー形式）。値はダミーか変数にする。</summary>
    private string Args(ObservedMessage message, string? user) => Flow(new JsonArray(message.Payload.Select(v => Dummy("arg", v, user)).ToArray()));

    private string ArgsLiteral(ObservedMessage message, string value) =>
        Flow(new JsonArray(message.Payload.Select(v => v is JsonObject o
            ? new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, NameField().IsMatch(p.Key) ? (JsonNode?)JsonValue.Create(value) : Dummy(p.Key, p.Value, null))))
            : Dummy("arg", v, null)).ToArray()));

    /// <summary>確認応答・イベントの引数の中での路（シナリオの save は引数の配列からの路）。</summary>
    private static string ArgsPath(ObservedMessage origin, string path) =>
        origin.Payload.Count == 1 && origin.Payload[0] is JsonObject && path.StartsWith("$.", StringComparison.Ordinal) ? "$[0]" + path[1..] : path;

    /// <summary>JSON の値を YAML のフロー形式にする。</summary>
    private static string Flow(JsonNode? node) => node switch
    {
        JsonObject o => "{ " + string.Join(", ", o.Select(p => $"{p.Key}: {Flow(p.Value)}")) + " }",
        JsonArray a => "[" + string.Join(", ", a.Select(Flow)) + "]",
        JsonValue v when v.TryGetValue<string>(out var s) => Q(s),
        JsonValue v => v.ToJsonString(),
        _ => "null",
    };

    private static string Q(string text) => DraftBuilder.Quote(text);

    [GeneratedRegex("(?i)choice|option|candidate|selectable|legal|playable|available")]
    private static partial Regex ChoiceName();

    [GeneratedRegex("(?i)name|nick|title|label|message|text|comment")]
    private static partial Regex NameField();
}
