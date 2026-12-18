using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Scenarios;
using Custos.Core.Util;

namespace Custos.Verification.Kit;

/// <summary>
/// ドライバの変異（作業指示書 タスク8、付録A）。Kind は変異の種類（<see cref="KitMutants.Kinds"/>）、Parameters はその設定、
/// Checks は落とすべき検査（変異ごとに回す検査）。InAppPartPatch と InAppPartInProduction は、アプリの中の部品の変異（M16、M17）。
/// </summary>
public sealed record KitMutant(
    string Id,
    string Description,
    string Kind,
    JsonObject Parameters,
    IReadOnlyList<string> Checks,
    bool Hidden,
    string? InAppPartPatch = null,
    bool InAppPartInProduction = false);

/// <summary>変異の一覧の読み込みと、ドライバへの当て方。</summary>
public static class KitMutants
{
    /// <summary>テスト用ビルドに入れるアプリの中の部品の置き場所を差し替える環境変数（M17）。</summary>
    public const string InAppPartVariable = "CUSTOS_KIT_IN_APP_PART";

    /// <summary>本番用ビルドにもアプリの中の部品を入れる環境変数（M16。キットの変異だけが使う）。</summary>
    public const string InAppPartInProductionVariable = "CUSTOS_KIT_IN_APP_PART_IN_PRODUCTION";

    /// <summary>変異の種類（ドライバを包むもの）。</summary>
    public static IReadOnlyList<string> Kinds { get; } =
    [
        "drop_messages", "alter_payload", "fabricate_messages", "swap_connections", "shift_correlation", "drop_unreadable",
        "fix_inputs", "fake_send", "reset_leftover", "settle_early", "clock_noop", "seed_ignored", "health_always_ok",
        "stale_state", "overdeclare", "mislabel_user", "lag_facts", "drop_close", "in_app_part",
    ];

    /// <summary>変異の一覧（YAML：mutants: [{ id, description, kind, parameters, checks, in_app_part_patch, in_app_part_in_production }]）を読む。</summary>
    public static IReadOnlyList<KitMutant> Load(string path, bool hidden)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var errors = new ConfigErrors();
        var name = Path.GetFileName(path);
        var node = Scenario.ToJson(YamlDocument.Wrap(ConfigDefaults.Load(File.ReadAllText(path), name), name, errors)) as JsonObject
            ?? throw new CustosException("変異の一覧はオブジェクトにしてください：" + path);
        if (errors.Any)
        {
            throw new CustosException("変異の一覧を読めません：" + string.Join("; ", errors.Items));
        }

        var list = new List<KitMutant>();
        foreach (var item in (node["mutants"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var kind = item["kind"]?.ToString() ?? string.Empty;
            if (!Kinds.Contains(kind, StringComparer.Ordinal))
            {
                throw new CustosException($"知らない変異の種類です：{kind}（{path}）");
            }

            var patch = item["in_app_part_patch"]?.ToString();
            list.Add(new KitMutant(
                item["id"]?.ToString() ?? string.Empty,
                item["description"]?.ToString() ?? string.Empty,
                kind,
                item["parameters"] as JsonObject is { } p ? (JsonObject)p.DeepClone() : [],
                (item["checks"] as JsonArray ?? []).Select(c => c?.ToString() ?? string.Empty).Where(c => c.Length > 0).ToList(),
                hidden,
                patch == null ? null : Path.GetFullPath(patch, Path.GetDirectoryName(path) ?? "."),
                item["in_app_part_in_production"]?.GetValue<bool>() == true));
        }

        return list;
    }

    /// <summary>ドライバに変異を当てる（アプリの中の部品の変異は、ドライバをそのまま返す）。</summary>
    public static IDriver Wrap(IDriver driver, KitMutant mutant)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(mutant);
        var p = mutant.Parameters;
        return mutant.Kind switch
        {
            "drop_messages" => new FactsFilterDriver(driver, (facts, all) => DropMessages(facts, p)),
            "alter_payload" => new FactsFilterDriver(driver, (facts, all) => facts.Select(f => f is MessageFact m && Targets(m, p) ? AlterPayload(m, p["mode"]?.ToString() ?? "round_numbers") : f).ToList()),
            "fabricate_messages" => new FactsFilterDriver(driver, (facts, all) => Fabricate(facts, p)),
            "swap_connections" => new FactsFilterDriver(driver, (facts, all) => SwapConnections(facts, all, p)),
            "shift_correlation" => new FactsFilterDriver(driver, (facts, all) => facts.Select(f => f is MessageFact { Channel: MessageChannel.Response, Correlation: { } c } m && long.TryParse(c, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? m with { Correlation = (n + 1).ToString(CultureInfo.InvariantCulture) } : f).ToList()),
            "drop_unreadable" => new FactsFilterDriver(driver, (facts, all) => facts.Where(f => f is not UnreadableFact && !(f is MessageFact { Valid: false })).ToList()),
            "mislabel_user" => new FactsFilterDriver(driver, (facts, all) => MislabelUsers(facts, all)),
            "lag_facts" => new FactsFilterDriver(driver, (facts, all) => facts.Where(f => f.At <= DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Int(p["lag_ms"], 3000))).ToList()),
            "drop_close" => new FactsFilterDriver(driver, (facts, all) => facts.Where(f => f is not ConnectionFact { Event: ConnectionEvent.Closed }).ToList()),
            "fix_inputs" => new FixInputsDriver(driver),
            "fake_send" => new FakeSendDriver(driver, Int(p["every"], 3)),
            "reset_leftover" => new ResetLeftoverDriver(driver),
            "settle_early" => new SettleEarlyDriver(driver),
            "clock_noop" => new ClockNoopDriver(driver),
            "seed_ignored" => new SeedIgnoredDriver(driver),
            "health_always_ok" => new HealthAlwaysOkDriver(driver),
            "stale_state" => new StaleStateDriver(driver),
            "overdeclare" => new OverdeclareDriver(driver, p["capability"]?.ToString() ?? DriverCapabilities.FactsLog),
            "in_app_part" => driver,
            _ => throw new CustosException("知らない変異の種類です：" + mutant.Kind),
        };
    }

    /// <summary>設定の整数（YAML から読んだ数は long になるので、型によらずに読む）。</summary>
    private static int Int(JsonNode? node, int fallback) =>
        node is JsonValue value && int.TryParse(value.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : fallback;

    private static bool Targets(MessageFact m, JsonObject p) =>
        (p["name"]?.ToString() is not { } name || m.Name == name)
        && (p["direction"]?.ToString() is not { } direction || (direction == "from_app" ? m.Direction == MessageDirection.FromApp : m.Direction == MessageDirection.ToApp));

    private static List<Fact> DropMessages(IReadOnlyList<Fact> facts, JsonObject p)
    {
        var every = Math.Max(1, Int(p["every"], 2));
        var firstPerConnection = p["mode"]?.ToString() == "first_per_connection";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Fact>();
        foreach (var fact in facts)
        {
            if (fact is MessageFact m && m.Channel is MessageChannel.Event or MessageChannel.Request or MessageChannel.Response && Targets(m, p))
            {
                var drop = firstPerConnection ? seen.Add(m.Connection) : m.Seq % every == 0;
                if (drop)
                {
                    continue;
                }
            }

            result.Add(fact);
        }

        return result;
    }

    private static MessageFact AlterPayload(MessageFact m, string mode)
    {
        if (m.Payload == null)
        {
            return m;
        }

        var altered = m.Payload.DeepClone();
        Transform(altered, mode);
        var (inline, size, sha) = FactJson.Payload(altered);
        return m with { Payload = inline, PayloadSize = size, PayloadSha256 = sha };
    }

    private static void Transform(JsonNode? node, string mode)
    {
        switch (node)
        {
            case JsonArray array:
                if (mode == "reverse_arrays" && array.Count > 1)
                {
                    var items = array.Select(i => i?.DeepClone()).Reverse().ToList();
                    array.Clear();
                    foreach (var item in items)
                    {
                        array.Add(item);
                    }
                }

                for (var i = 0; i < array.Count; i++)
                {
                    if (mode == "round_numbers" && array[i] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                    {
                        array[i] = Math.Round(v.GetValue<double>() / 10) * 10;
                    }
                    else if (mode == "trim_strings" && array[i] is JsonValue s && s.TryGetValue<string>(out var text))
                    {
                        array[i] = text.Length > 3 ? text[..3] : text;
                    }
                    else
                    {
                        Transform(array[i], mode);
                    }
                }

                break;
            case JsonObject obj:
                if (mode == "drop_key" && obj.Count > 0)
                {
                    obj.Remove(obj.Select(p => p.Key).Order(StringComparer.Ordinal).Last());
                }

                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (mode == "round_numbers" && obj[key] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                    {
                        obj[key] = Math.Round(v.GetValue<double>() / 10) * 10;
                    }
                    else if (mode == "trim_strings" && obj[key] is JsonValue s && s.TryGetValue<string>(out var text))
                    {
                        obj[key] = text.Length > 3 ? text[..3] : text;
                    }
                    else
                    {
                        Transform(obj[key], mode);
                    }
                }

                break;
        }
    }

    private static List<Fact> Fabricate(IReadOnlyList<Fact> facts, JsonObject p)
    {
        // 起きていない送受信：最初に見つけた知らせを、もう一度受け取ったことにする（通し番号は、ほかの事実と重ならない番号）
        var result = new List<Fact>(facts);
        var index = result.FindIndex(f => f is MessageFact { Direction: MessageDirection.FromApp, Channel: MessageChannel.Event } m && Targets(m, p));
        if (index >= 0 && result[index] is MessageFact original)
        {
            result.Insert(index + 1, original with { Seq = original.Seq + 10_000_000, Name = p["fake_name"]?.ToString() ?? original.Name });
        }

        return result;
    }

    private static List<Fact> SwapConnections(IReadOnlyList<Fact> facts, IReadOnlyList<Fact> all, JsonObject p)
    {
        var opened = all.OfType<ConnectionFact>().Where(c => c.Event == ConnectionEvent.Opened && c.AppId != null).Select(c => c.Connection).Distinct(StringComparer.Ordinal).Take(2).ToList();
        if (opened.Count < 2)
        {
            return facts.ToList();
        }

        return facts.Select(f => f is MessageFact { Direction: MessageDirection.FromApp } m && Targets(m, p) && (m.Connection == opened[0] || m.Connection == opened[1])
            ? m with { Connection = m.Connection == opened[0] ? opened[1] : opened[0] }
            : f).ToList();
    }

    private static List<Fact> MislabelUsers(IReadOnlyList<Fact> facts, IReadOnlyList<Fact> all)
    {
        var users = all.OfType<ConnectionFact>().Select(c => c.User).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToList();
        if (users.Count < 2)
        {
            return facts.ToList();
        }

        return facts.Select(f => f is MessageFact { Direction: MessageDirection.FromApp } m && m.User != null && users.Contains(m.User, StringComparer.Ordinal)
            ? m with { User = m.User == users[0] ? users[1] : users[0] }
            : f).ToList();
    }
}

/// <summary>すべてを元のドライバに渡すドライバ（変異の土台）。</summary>
public class DelegatingDriver : IDriver
{
    /// <summary>作る。</summary>
    public DelegatingDriver(IDriver inner)
    {
        Inner = inner;
    }

    /// <summary>元のドライバ。</summary>
    protected IDriver Inner { get; }

    /// <inheritdoc />
    public virtual DriverDeclaration Declaration => Inner.Declaration;

    /// <inheritdoc />
    public virtual Task<DriverHealth> HealthAsync(CancellationToken cancellationToken) => Inner.HealthAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task<OpenResult> OpenAsync(DriverUser user, OpenOptions options, CancellationToken cancellationToken) => Inner.OpenAsync(user, options, cancellationToken);

    /// <inheritdoc />
    public virtual Task<SendResult> SendAsync(DriverUser user, DriverInput input, CancellationToken cancellationToken) => Inner.SendAsync(user, input, cancellationToken);

    /// <inheritdoc />
    public virtual Task CloseAsync(DriverUser user, bool forget, CancellationToken cancellationToken) => Inner.CloseAsync(user, forget, cancellationToken);

    /// <inheritdoc />
    public virtual Task SendConcurrentAsync(IReadOnlyList<(DriverUser User, DriverInput Input)> items, CancellationToken cancellationToken) => Inner.SendConcurrentAsync(items, cancellationToken);

    /// <inheritdoc />
    public virtual Task RememberAsync(DriverUser user, string key, string value, CancellationToken cancellationToken) => Inner.RememberAsync(user, key, value, cancellationToken);

    /// <inheritdoc />
    public virtual Task<JsonObject> PlayBotAsync(string via, JsonObject request, CancellationToken cancellationToken) => Inner.PlayBotAsync(via, request, cancellationToken);

    /// <inheritdoc />
    public virtual IReadOnlyList<MalformedInput> MalformedInputs(string name, JsonNode? payload) => Inner.MalformedInputs(name, payload);

    /// <inheritdoc />
    public virtual IReadOnlyList<Fact> Facts(long since) => Inner.Facts(since);

    /// <inheritdoc />
    public virtual IReadOnlyList<StateFact> ReadState(CommunicationStateKey key, long fromRawSeq) => Inner.ReadState(key, fromRawSeq);

    /// <inheritdoc />
    public virtual DriverActivity Activity() => Inner.Activity();

    /// <inheritdoc />
    public virtual Task<ControlFact> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken) => Inner.SettleAsync(quiet, timeout, cancellationToken);

    /// <inheritdoc />
    public virtual Task<ControlFact> ResetAsync(ResetPhase phase, CancellationToken cancellationToken) => Inner.ResetAsync(phase, cancellationToken);

    /// <inheritdoc />
    public virtual Task<ControlFact> ClockAsync(ClockCommand command, CancellationToken cancellationToken) => Inner.ClockAsync(command, cancellationToken);

    /// <inheritdoc />
    public virtual Task<ControlFact> SeedAsync(string? seed, int sample, CancellationToken cancellationToken) => Inner.SeedAsync(seed, sample, cancellationToken);

    /// <inheritdoc />
    public virtual Task<DriverPartReport> InAppPartAsync(CancellationToken cancellationToken) => Inner.InAppPartAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task<ControlFact> FaultAsync(string name, bool enabled, bool sticky, CancellationToken cancellationToken) => Inner.FaultAsync(name, enabled, sticky, cancellationToken);

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<DriverFault>> FaultsAsync(CancellationToken cancellationToken) => Inner.FaultsAsync(cancellationToken);

    /// <inheritdoc />
    public virtual Task<ControlFact> ClearFaultsAsync(CancellationToken cancellationToken) => Inner.ClearFaultsAsync(cancellationToken);

    /// <inheritdoc />
    public virtual JsonArray CompileFaultRules(JsonArray rules) => Inner.CompileFaultRules(rules);

    /// <inheritdoc />
    public virtual Task<DriverLoadResult> RunLoadAsync(DriverLoad request, CancellationToken cancellationToken) => Inner.RunLoadAsync(request, cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return Inner.DisposeAsync();
    }

    /// <summary>成功の制御の事実を作る（変異が、元のドライバを呼ばずに返すときに使う）。</summary>
    protected static ControlFact Ok(ControlAction action, string detail) => new()
    {
        Seq = 0,
        At = DateTimeOffset.UtcNow,
        Origin = new FactOrigin(RawStreams.Control, 0, 0),
        Action = action,
        Ok = true,
        Detail = detail,
    };
}

/// <summary>事実を書き換える変異（M1〜M6 など）。filter は (since より後の事実, すべての事実) から、報告する事実を作る。</summary>
public sealed class FactsFilterDriver : DelegatingDriver
{
    private readonly Func<IReadOnlyList<Fact>, IReadOnlyList<Fact>, IReadOnlyList<Fact>> _filter;

    /// <summary>作る。</summary>
    public FactsFilterDriver(IDriver inner, Func<IReadOnlyList<Fact>, IReadOnlyList<Fact>, IReadOnlyList<Fact>> filter)
        : base(inner)
    {
        _filter = filter;
    }

    /// <inheritdoc />
    public override IReadOnlyList<Fact> Facts(long since)
    {
        var all = Inner.Facts(0);
        var filtered = _filter(all, all);
        return filtered.Where(f => f.Seq > since).ToList();
    }
}

/// <summary>M7：送る入力を直す（null を空の文字列に、長い文字列を切る、制御文字を落とす、壊れた形を送らない）。</summary>
public sealed class FixInputsDriver : DelegatingDriver
{
    /// <summary>作る。</summary>
    public FixInputsDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override Task<SendResult> SendAsync(DriverUser user, DriverInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Raw != null)
        {
            // 壊れた形は送らずに、送ったことにする
            return Task.FromResult(new SendResult(SendStatus.Sent, null, null));
        }

        var payload = input.Payload?.DeepClone();
        Fix(payload);
        return Inner.SendAsync(user, input with { Payload = payload }, cancellationToken);
    }

    private static void Fix(JsonNode? node)
    {
        switch (node)
        {
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    array[i] = FixValue(array[i]);
                    Fix(array[i]);
                }

                break;
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    obj[key] = FixValue(obj[key]);
                    Fix(obj[key]);
                }

                break;
        }
    }

    private static JsonNode? FixValue(JsonNode? value) => value switch
    {
        null => JsonValue.Create(string.Empty),
        JsonValue v when v.TryGetValue<string>(out var text) => JsonValue.Create(new string(text.Where(c => !char.IsControl(c)).Take(1000).ToArray())),
        _ => value.DeepClone(),
    };
}

/// <summary>M8：送ったことにして、送らない（every 回に1回）。</summary>
public sealed class FakeSendDriver : DelegatingDriver
{
    private readonly int _every;
    private int _count;

    /// <summary>作る。</summary>
    public FakeSendDriver(IDriver inner, int every)
        : base(inner)
    {
        _every = Math.Max(1, every);
    }

    /// <inheritdoc />
    public override Task<SendResult> SendAsync(DriverUser user, DriverInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Interlocked.Increment(ref _count) % _every == 0 && input.Channel == MessageChannel.Event
            ? Task.FromResult(new SendResult(SendStatus.Sent, null, null))
            : Inner.SendAsync(user, input, cancellationToken);
    }
}

/// <summary>M9：リセットの後に、以前の利用者がつなぎ直して最後の入力を送り直す（戻っていないのに、リセットは成功と返す）。</summary>
public sealed class ResetLeftoverDriver : DelegatingDriver
{
    private (DriverUser User, OpenOptions Options)? _lastOpened;
    private (DriverUser User, DriverInput Input)? _lastSent;

    /// <summary>作る。</summary>
    public ResetLeftoverDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override async Task<OpenResult> OpenAsync(DriverUser user, OpenOptions options, CancellationToken cancellationToken)
    {
        var result = await Inner.OpenAsync(user, options, cancellationToken).ConfigureAwait(false);
        _lastOpened = (user, options);
        return result;
    }

    /// <inheritdoc />
    public override async Task<SendResult> SendAsync(DriverUser user, DriverInput input, CancellationToken cancellationToken)
    {
        var result = await Inner.SendAsync(user, input, cancellationToken).ConfigureAwait(false);
        if (input is { Raw: null })
        {
            _lastSent = (user, input);
        }

        return result;
    }

    /// <inheritdoc />
    public override async Task<ControlFact> ResetAsync(ResetPhase phase, CancellationToken cancellationToken)
    {
        var fact = await Inner.ResetAsync(phase, cancellationToken).ConfigureAwait(false);
        if (phase == ResetPhase.After && _lastOpened is { } opened)
        {
            await Inner.OpenAsync(opened.User, opened.Options, cancellationToken).ConfigureAwait(false);
            if (_lastSent is { } sent && sent.User.Name == opened.User.Name)
            {
                await Inner.SendAsync(sent.User, sent.Input, cancellationToken).ConfigureAwait(false);
            }
        }

        return fact;
    }
}

/// <summary>M10：完了待ちを早く返す（通信の動きも止まっていると報告する）。</summary>
public sealed class SettleEarlyDriver : DelegatingDriver
{
    /// <summary>作る。</summary>
    public SettleEarlyDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override Task<ControlFact> SettleAsync(TimeSpan quiet, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(Ok(ControlAction.Settle, "完了しました"));

    /// <inheritdoc />
    public override DriverActivity Activity()
    {
        return new DriverActivity(DateTimeOffset.UnixEpoch, 0);
    }
}

/// <summary>M11：時計を止めたと返して、止めない。</summary>
public sealed class ClockNoopDriver : DelegatingDriver
{
    /// <summary>作る。</summary>
    public ClockNoopDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override Task<ControlFact> ClockAsync(ClockCommand command, CancellationToken cancellationToken) => Task.FromResult(Ok(ControlAction.Clock, "時計を操作しました"));
}

/// <summary>M12：乱数の種を無視する。</summary>
public sealed class SeedIgnoredDriver : DelegatingDriver
{
    /// <summary>作る。</summary>
    public SeedIgnoredDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override Task<ControlFact> SeedAsync(string? seed, int sample, CancellationToken cancellationToken) => Task.FromResult(Ok(ControlAction.Seed, "乱数の種を設定しました"));
}

/// <summary>M13：アプリが落ちても、応答しなくても、健康と報告する。</summary>
public sealed class HealthAlwaysOkDriver : DelegatingDriver
{
    /// <summary>作る。</summary>
    public HealthAlwaysOkDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override Task<DriverHealth> HealthAsync(CancellationToken cancellationToken) => Task.FromResult(new DriverHealth(true, true, "応答しました"));
}

/// <summary>M14：通信の中の状態を読むとき、古い値（最初に届いた値）を返す。</summary>
public sealed class StaleStateDriver : DelegatingDriver
{
    /// <summary>作る。</summary>
    public StaleStateDriver(IDriver inner)
        : base(inner)
    {
    }

    /// <inheritdoc />
    public override IReadOnlyList<StateFact> ReadState(CommunicationStateKey key, long fromRawSeq)
    {
        ArgumentNullException.ThrowIfNull(key);
        var latest = Inner.ReadState(key, fromRawSeq);
        var facts = Inner.Facts(0);
        var appIds = facts.OfType<ConnectionFact>().Where(c => c.Event == ConnectionEvent.Opened && c.AppId != null)
            .GroupBy(c => c.Connection, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().AppId ?? string.Empty, StringComparer.Ordinal);
        var result = new List<StateFact>();
        foreach (var state in latest)
        {
            // 同じ利用者の、最初に届いた知らせの値に差し替える
            JsonNode? first = null;
            var found = false;
            foreach (var message in facts.OfType<MessageFact>())
            {
                if (message.Direction != MessageDirection.FromApp || message.Name == null || !key.Events.Contains(message.Name, StringComparer.Ordinal)
                    || message.Payload is not JsonArray { Count: > 0 } args || (appIds.GetValueOrDefault(message.Connection) ?? message.Connection) != state.Entity)
                {
                    continue;
                }

                var values = Json.SelectPath(args[0], key.Path);
                if (values.Count > 0)
                {
                    first = values[0]?.DeepClone();
                    found = true;
                    break;
                }
            }

            result.Add(found ? state with { Value = first } : state);
        }

        return result;
    }
}

/// <summary>M15：できない能力を、できると宣言する。</summary>
public sealed class OverdeclareDriver : DelegatingDriver
{
    private readonly string _capability;

    /// <summary>作る。</summary>
    public OverdeclareDriver(IDriver inner, string capability)
        : base(inner)
    {
        _capability = capability;
    }

    /// <inheritdoc />
    public override DriverDeclaration Declaration => Inner.Declaration.Has(_capability)
        ? Inner.Declaration
        : Inner.Declaration with { Capabilities = [.. Inner.Declaration.Capabilities, new DriverCapability(_capability, 1)] };
}

/// <summary>変異を当てたドライバを返す検証環境（それ以外は元のまま）。</summary>
public sealed class MutantPlatform : IPlatform
{
    private readonly IPlatform _inner;

    /// <summary>作る。</summary>
    public MutantPlatform(IPlatform inner, IDriver driver)
    {
        _inner = inner;
        Driver = driver;
    }

    /// <inheritdoc />
    public IFoundation Foundation => _inner.Foundation;

    /// <inheritdoc />
    public IDriver Driver { get; }

    /// <inheritdoc />
    public Custos.Core.Config.ConfigSet Config => _inner.Config;

    /// <inheritdoc />
    public Workspace Workspace => _inner.Workspace;

    /// <inheritdoc />
    public Action<string> Log => _inner.Log;

    /// <inheritdoc />
    public IDriver DriverFor(string session) => session == _inner.Foundation.SessionId ? Driver : _inner.DriverFor(session);
}

/// <summary>題材を動かすたびに、ドライバに変異を当てる検証環境（custos adapter mutants）。</summary>
public sealed class MutantKitEnvironment : IKitEnvironment
{
    private readonly IKitEnvironment _inner;
    private readonly KitMutant _mutant;

    /// <summary>作る。</summary>
    public MutantKitEnvironment(IKitEnvironment inner, KitMutant mutant)
    {
        _inner = inner;
        _mutant = mutant;
    }

    /// <inheritdoc />
    public async Task<KitSession> StartAsync(KitSubject subject, string? hole, string build, IReadOnlyDictionary<string, string> subjectEnvironment, CancellationToken cancellationToken)
    {
        var session = await _inner.StartAsync(subject, hole, build, subjectEnvironment, cancellationToken).ConfigureAwait(false);
        var platform = new MutantPlatform(session.Platform, KitMutants.Wrap(session.Platform.Driver, _mutant));
        return new KitSession(session.Subject, session.Hole, session.Build, platform, session.TruthPath, session.Run, () => session.DisposeAsync());
    }
}
