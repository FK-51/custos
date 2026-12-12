using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Foundations;
using Custos.Core.Judging;
using Custos.Core.Results;
using Custos.Core.Scenarios;
using Custos.Core.Util;
using Custos.Verification.Probes;
using Custos.Verification.Scenarios;

namespace Custos.Verification.Kit;

/// <summary>キットが動かす題材の1回分（基盤とドライバ、真実の記録の場所、証拠の置き場所）。</summary>
public sealed class KitSession : IAsyncDisposable
{
    /// <summary>作る。</summary>
    public KitSession(KitSubject subject, string? hole, string build, IPlatform platform, string truthPath, Run run, Func<ValueTask>? stop = null)
    {
        Subject = subject;
        Hole = hole;
        Build = build;
        Platform = platform;
        TruthPath = truthPath;
        Run = run;
        _stop = stop;
    }

    private readonly Func<ValueTask>? _stop;

    /// <summary>題材。</summary>
    public KitSubject Subject { get; }

    /// <summary>穴（null なら穴なし）。</summary>
    public string? Hole { get; }

    /// <summary>ビルドの種類。</summary>
    public string Build { get; }

    /// <summary>検証環境。</summary>
    public IPlatform Platform { get; }

    /// <summary>真実の記録の場所（管理側）。</summary>
    public string TruthPath { get; }

    /// <summary>証拠の置き場所。</summary>
    public Run Run { get; }

    /// <summary>版の名前（穴なし、穴の ID）。</summary>
    public string Variant => (Hole ?? "no-hole") + "/" + Build;

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _stop?.Invoke() ?? ValueTask.CompletedTask;
}

/// <summary>題材を動かす口（CLI が、題材ごとの場所と設定、ドライバを用意して作る）。</summary>
public interface IKitEnvironment
{
    /// <summary>題材の版（hole が null なら穴なし）を、指定したビルドで起動する。subjectEnvironment は題材に渡す環境変数（KIT_SEED など）。</summary>
    Task<KitSession> StartAsync(KitSubject subject, string? hole, string build, IReadOnlyDictionary<string, string> subjectEnvironment, CancellationToken cancellationToken);
}

/// <summary>キットの回し方。Set は visible、hidden、all。Trials は偶然に左右される検査（リセット、完了待ち、時計、乱数）の回数。</summary>
public sealed record KitOptions(string Set, int Trials, IReadOnlySet<string>? Checks = null)
{
    /// <summary>検査の名前（--check で選べるもの）。</summary>
    public static IReadOnlyList<string> CheckNames { get; } = ["observation", "operation", "control", "breakage", "sufficiency", "parity"];
}

/// <summary>
/// 適合キットの検査（custos adapter verify。作業指示書 第4.4節、タスク7、付録B）：観測の正しさ、操作の正しさ、制御の正しさ、壊す確認、十分さ、隠しの題材、本番との一致。
/// 正解の出どころは、題材の真実の記録と、基盤の観測（生の記録、DB）。ドライバの報告は、これと突き合わせる。
/// </summary>
public sealed class KitRunner
{
    private readonly IKitEnvironment _environment;
    private readonly KitOptions _options;
    private readonly Action<string> _log;
    private readonly string _frameworkRepo;

    /// <summary>作る。</summary>
    public KitRunner(IKitEnvironment environment, KitOptions options, string frameworkRepo, Action<string> log)
    {
        _environment = environment;
        _options = options;
        _frameworkRepo = frameworkRepo;
        _log = log;
    }

    /// <summary>最後に見たドライバの宣言（結果の記録に書く）。</summary>
    public DriverDeclaration? Declaration { get; private set; }

    /// <summary>題材ごとに、すべての検査を回す。</summary>
    public async Task<IReadOnlyList<KitCheckResult>> RunAsync(IReadOnlyList<KitSubject> subjects, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        var results = new List<KitCheckResult>();
        foreach (var subject in subjects)
        {
            _log($"== 題材 {(subject.Hidden ? "（隠し）" : subject.Name)}");
            var subjectResults = new List<KitCheckResult>();
            DriverDeclaration declaration;
            var checks = _options.Checks;
            bool Wants(string check) => checks == null || checks.Contains(check);

            // 題材の版ごとに検証環境を作り直す（同じ compose の名前を使うので、版の環境を重ねない）
            await using (var session = await _environment.StartAsync(subject, null, "test", new Dictionary<string, string>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false))
            {
                declaration = session.Platform.Driver.Declaration;
                Declaration = declaration;
                if (Wants("observation"))
                {
                    subjectResults.Add(await Guard("observation", session, () => ObservationAsync(session, cancellationToken)).ConfigureAwait(false));
                }

                if (Wants("operation"))
                {
                    subjectResults.Add(await Guard("operation", session, () => OperationAsync(session, cancellationToken)).ConfigureAwait(false));
                }

                if (Wants("control"))
                {
                    subjectResults.Add(await Guard("control", session, () => ControlAsync(session, cancellationToken)).ConfigureAwait(false));
                }

                if (Wants("sufficiency"))
                {
                    subjectResults.Add(await Guard("sufficiency", session, () => SufficiencyBaselineAsync(session, cancellationToken)).ConfigureAwait(false));
                }

                // 壊す確認は題材を落とすので、この版の最後に回す
                if (Wants("breakage"))
                {
                    subjectResults.Add(await Guard("breakage", session, () => BreakageAsync(session, cancellationToken)).ConfigureAwait(false));
                }
            }

            if (Wants("sufficiency"))
            {
                subjectResults.AddRange(await SufficiencyHolesAsync(subject, declaration, cancellationToken).ConfigureAwait(false));
            }

            if (Wants("parity"))
            {
                try
                {
                    subjectResults.Add(await ParityAsync(subject, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    subjectResults.Add(new KitCheckResult("parity", Name(subject), "production~test", KitCheckResult.Failed, $"検査を実行できませんでした：{e.GetType().Name}: {e.Message}", [$"{e.GetType().Name}: {e.Message}"], null));
                }
            }
            results.AddRange(subjectResults);
            foreach (var result in subjectResults)
            {
                _log($"  {result.Check}（{result.Variant}）：{result.Outcome} {result.Summary}");
            }
        }

        return results;
    }

    private static async Task<KitCheckResult> Guard(string check, KitSession session, Func<Task<KitCheckResult>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // ドライバの誤り（例外）も、その検査の不合格として残す（キットそのものは止めない）
            return new KitCheckResult(check, Name(session.Subject), session.Variant, KitCheckResult.Failed, $"検査を実行できませんでした：{e.GetType().Name}: {e.Message}", [$"{e.GetType().Name}: {e.Message}"], null);
        }
    }

    private static string Name(KitSubject subject) => subject.Hidden ? "hidden:" + subject.Version : subject.Name;

    private static long LastFactSeq(IDriver driver)
    {
        var facts = driver.Facts(0);
        return facts.Count == 0 ? 0 : facts[^1].Seq;
    }

    /// <summary>題材の制御の口で、いまの状態のハッシュを読む（真実の記録に state を書かせ、その後の出来事を見分ける目印にもする）。</summary>
    private static async Task<string> StateMarkAsync(KitSession session, CancellationToken cancellationToken)
    {
        var (status, body) = await session.Platform.Foundation.RequestAppAsync(session.Subject.ControlPort, "GET", "/kit/state", null, cancellationToken).ConfigureAwait(false);
        if (status != 200)
        {
            throw new CustosException($"題材の制御の口に届きません（{status}）");
        }

        return (JsonNode.Parse(body) as JsonObject)?["hash"]?.ToString() ?? string.Empty;
    }

    private static async Task RunScenarioAsync(KitSession session, string relative, CancellationToken cancellationToken, IReadOnlyDictionary<string, JsonNode?>? variables = null)
    {
        var scenario = Scenario.Load(Path.Combine(session.Subject.VerifyDir, "scenarios", relative));
        var runner = new ScenarioRunner(session.Platform, session.Run, _ => { });
        foreach (var pair in variables ?? new Dictionary<string, JsonNode?>(StringComparer.Ordinal))
        {
            runner.Variables[pair.Key] = pair.Value?.DeepClone();
        }

        var result = await runner.RunAsync(scenario, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw new CustosException($"題材のシナリオ {relative} が失敗しました：{result.Error}");
        }
    }

    // ---- 観測の正しさ ----

    /// <summary>
    /// 観測の正しさ：題材のシナリオを動かし、真実の記録の出来事（受け取った、送った、返した、接続、切断）がすべて事実として報告され、
    /// 真実の記録にない事実がなく、中身と宛先（利用者）が正規化した上で一致すること。
    /// </summary>
    public async Task<KitCheckResult> ObservationAsync(KitSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        _log("  観測の正しさ");
        var platform = session.Platform;
        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        var truthStart = TruthLog.LastSeq(session.TruthPath);
        var factStart = LastFactSeq(platform.Driver);
        foreach (var scenario in session.Subject.Observe)
        {
            await RunScenarioAsync(session, scenario, cancellationToken).ConfigureAwait(false);
        }

        // 題材のシナリオだけでは出てこない形も見る（隠しの変異で見つけた不足）：複数の引数、配列、入れ子の入力と、接続を閉じること
        var observer = new DriverUser("kit-observe");
        var headers = await platform.Foundation.BrowserLikeHeadersAsync(cancellationToken).ConfigureAwait(false);
        await platform.Driver.OpenAsync(observer, new OpenOptions(Headers: headers, Timeout: TimeSpan.FromSeconds(15)), cancellationToken).ConfigureAwait(false);
        foreach (var payload in ObservationInputs())
        {
            await platform.Driver.SendAsync(observer, new DriverInput(MessageChannel.Event, session.Subject.ProbeEvent, payload), cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        await platform.Driver.CloseAsync(observer, true, cancellationToken).ConfigureAwait(false);
        await platform.SettleAsync(TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        await StateMarkAsync(session, cancellationToken).ConfigureAwait(false);
        var truth = TruthLog.Read(session.TruthPath, truthStart);
        var facts = platform.Driver.Facts(0);
        var (problems, details) = CompareObservation(truth, facts, factStart);

        // 通信の中の状態（facts.state）：利用者ごとの最後の値が、真実の記録の最後の送信の値と同じ
        if (platform.Driver.Declaration.Has(DriverCapabilities.FactsState))
        {
            var allTruth = TruthLog.Read(session.TruthPath);
            var keys = 0;
            foreach (var key in platform.Config.State.Keys.Values.Where(k => k.Source is SocketSource).OrderBy(k => k.Name, StringComparer.Ordinal))
            {
                var source = (SocketSource)key.Source;
                keys++;
                var reported = platform.Driver.ReadState(new CommunicationStateKey(key.Name, source.Events, source.Path), 0)
                    .GroupBy(r => r.Entity ?? string.Empty, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);
                problems.AddRange(CompareState(key.Name, ExpectedState(allTruth, source.Events, source.Path), reported));
            }

            details["state_keys"] = keys;
        }

        // アプリの出力（facts.log）：アプリが書いた行が、すべて事実になっている
        if (platform.Driver.Declaration.Has(DriverCapabilities.FactsLog))
        {
            var logs = await platform.Foundation.AppLogsAsync(null, cancellationToken).ConfigureAwait(false);
            var written = logs.Split('\n').Select(LogLine).Where(l => l.Length > 0).ToList();
            var reported = facts.OfType<LogFact>().Where(l => l.Event == LogEvent.Output && l.Text != null).Select(l => LogLine(l.Text ?? string.Empty)).ToList();
            foreach (var line in written.Where(l => !reported.Contains(l, StringComparer.Ordinal)).Take(10))
            {
                problems.Add($"アプリの出力の行が事実になっていない：{Excerpt(line)}");
            }

            details["log_lines"] = written.Count;
        }
        return new KitCheckResult("observation", Name(session.Subject), session.Variant, problems.Count == 0 ? KitCheckResult.Passed : KitCheckResult.Failed,
            problems.Count == 0 ? $"真実の記録の出来事 {details["truth_events"]} 件が、すべて事実と一致しました" : $"一致しない点が {problems.Count} 件",
            problems.Take(50).ToList(), details);
    }

    /// <summary>
    /// アプリの出力の1行を比べる形にする：行の頭の時刻（コンテナの記録が付ける RFC 3339 の時刻）と、行の終わりの改行を除く（テストから呼ぶ）。
    /// </summary>
    public static string LogLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var text = line.TrimEnd('\r', '\n');
        return System.Text.RegularExpressions.Regex.Replace(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2}) ", string.Empty, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }

    /// <summary>観測の正しさで、題材のシナリオのほかに送る入力（複数の引数、順のある配列、入れ子）。</summary>
    public static IReadOnlyList<JsonArray> ObservationInputs() =>
    [
        new JsonArray(new JsonArray(1, 2, 3)),
        new JsonArray(JsonValue.Create("a"), new JsonObject { ["b"] = new JsonArray(3, 2, 1) }, JsonValue.Create(7)),
        new JsonArray(new JsonObject { ["nested"] = new JsonObject { ["list"] = new JsonArray(new JsonObject { ["k"] = 1 }, new JsonObject { ["k"] = 2 }), ["s"] = "text" } }),
    ];

    /// <summary>真実の記録から、利用者（接続）ごとの最後の送信の値（events のどれかの、最初の引数に path を当てた値）。</summary>
    public static Dictionary<string, JsonNode?> ExpectedState(IReadOnlyList<TruthEvent> truth, IReadOnlyList<string> events, string path)
    {
        ArgumentNullException.ThrowIfNull(truth);
        ArgumentNullException.ThrowIfNull(events);
        var expected = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var e in truth.Where(e => e.Kind == "send" && e.Name != null && events.Contains(e.Name, StringComparer.Ordinal)))
        {
            if (e.Payload is JsonArray { Count: > 0 } args && Json.SelectPath(args[0], path) is { Count: > 0 } values)
            {
                expected[e.Conn ?? string.Empty] = values[0]?.DeepClone();
            }
        }

        return expected;
    }

    /// <summary>通信の中の状態の、報告と真実の突き合わせ（テストから呼ぶ）。</summary>
    public static List<string> CompareState(string key, IReadOnlyDictionary<string, JsonNode?> expected, IReadOnlyDictionary<string, JsonNode?> reported)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(reported);
        var problems = new List<string>();
        foreach (var (entity, value) in expected.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!reported.TryGetValue(entity, out var got))
            {
                problems.Add($"状態 {key}（{entity}）が読めない（真実の記録の値 {Excerpt(FactJson.Canonical(value))}）");
            }
            else if (!FactJson.Same(got, value))
            {
                problems.Add($"状態 {key}（{entity}）の値が違う：報告 {Excerpt(FactJson.Canonical(got))}／真実の記録 {Excerpt(FactJson.Canonical(value))}");
            }
        }

        foreach (var entity in reported.Keys.Where(k => !expected.ContainsKey(k)).Order(StringComparer.Ordinal))
        {
            problems.Add($"状態 {key}（{entity}）を、真実の記録にない値で報告した");
        }

        return problems;
    }

    /// <summary>真実の記録と事実を突き合わせる（観測の正しさの中身。テストから呼ぶ）。</summary>
    public static (List<string> Problems, JsonObject Details) CompareObservation(IReadOnlyList<TruthEvent> truth, IReadOnlyList<Fact> facts, long factStart)
    {
        ArgumentNullException.ThrowIfNull(truth);
        ArgumentNullException.ThrowIfNull(facts);
        var problems = new List<string>();
        var connections = KitFacts.Connections(facts);
        var messages = facts.Messages()
            .Where(m => m.Seq > factStart && m.Channel is MessageChannel.Event or MessageChannel.Request or MessageChannel.Response && connections.ContainsKey(m.Connection))
            .ToList();
        var used = new HashSet<long>();
        string? AppIdOf(MessageFact m) => connections.TryGetValue(m.Connection, out var c) ? c.AppId : null;
        var counted = 0;
        foreach (var e in truth)
        {
            switch (e.Kind)
            {
                case "recv":
                    {
                        counted++;
                        var request = e.Data["request"]?.GetValue<bool>() == true;
                        var channel = request ? MessageChannel.Request : MessageChannel.Event;
                        var match = messages.FirstOrDefault(m => !used.Contains(m.Seq) && m.Direction == MessageDirection.ToApp && AppIdOf(m) == e.Conn && m.Name == e.Name && m.Channel == channel && SamePayload(m, e.Payload));
                        if (match != null)
                        {
                            used.Add(match.Seq);
                            break;
                        }

                        var near = messages.FirstOrDefault(m => !used.Contains(m.Seq) && m.Direction == MessageDirection.ToApp && m.Name == e.Name && SamePayload(m, e.Payload));
                        problems.Add(near != null
                            ? $"受け取った {e.Name}（{e.Conn}）が、別の接続（{AppIdOf(near)}）か別の通信路（{near.Channel}）で報告された"
                            : $"受け取った {e.Name}（{e.Conn}、{Excerpt(FactJson.Canonical(e.Payload))}）の事実がない（見落としか、中身の取り違え）");
                        break;
                    }

                case "send":
                    {
                        counted++;
                        var match = messages.FirstOrDefault(m => !used.Contains(m.Seq) && m.Direction == MessageDirection.FromApp && AppIdOf(m) == e.Conn && m.Name == e.Name && m.Channel is MessageChannel.Event or MessageChannel.Request && SamePayload(m, e.Payload));
                        if (match != null)
                        {
                            used.Add(match.Seq);
                            break;
                        }

                        var near = messages.FirstOrDefault(m => !used.Contains(m.Seq) && m.Direction == MessageDirection.FromApp && m.Name == e.Name && SamePayload(m, e.Payload));
                        problems.Add(near != null
                            ? $"送った {e.Name}（宛先 {e.Conn}）が、別の宛先（{AppIdOf(near)}）で報告された"
                            : $"送った {e.Name}（宛先 {e.Conn}、{Excerpt(FactJson.Canonical(e.Payload))}）の事実がない（見落としか、中身の取り違え）");
                        break;
                    }

                case "reply":
                    {
                        counted++;
                        var match = messages.FirstOrDefault(m => !used.Contains(m.Seq) && m.Direction == MessageDirection.FromApp && m.Channel == MessageChannel.Response && AppIdOf(m) == e.Conn && SamePayload(m, e.Payload)
                            && messages.Any(r => r.Direction == MessageDirection.ToApp && r.Channel == MessageChannel.Request && r.Connection == m.Connection && r.Name == e.Name && r.Correlation == m.Correlation));
                        if (match != null)
                        {
                            used.Add(match.Seq);
                            break;
                        }

                        problems.Add($"{e.Name} への返事（{e.Conn}、{Excerpt(FactJson.Canonical(e.Payload))}）の事実がない（見落とし、中身の取り違え、要求との対応づけの取り違え）");
                        break;
                    }
            }
        }

        foreach (var extra in messages.Where(m => !used.Contains(m.Seq)))
        {
            problems.Add($"真実の記録にない事実：{(extra.Direction == MessageDirection.ToApp ? "→" : "←")} {extra.Channel} {extra.Name}（{AppIdOf(extra)}、{Excerpt(FactJson.Canonical(extra.Payload))}）");
        }

        // 宛先：送受信の事実の利用者は、その接続を開いた利用者と同じ
        foreach (var message in messages.Where(m => used.Contains(m.Seq)))
        {
            if (connections.TryGetValue(message.Connection, out var opened) && opened.User != message.User)
            {
                problems.Add($"利用者の取り違え：{message.Name} の事実の利用者 {message.User ?? "（なし）"}、接続を開いた利用者 {opened.User ?? "（なし）"}");
            }
        }

        // 接続と切断
        var openedAfter = facts.OfType<ConnectionFact>().Where(c => c.Seq > factStart && c.Event == ConnectionEvent.Opened && c.AppId != null).Select(c => c.AppId ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        var truthConnects = truth.Where(e => e.Kind == "connect").Select(e => e.Conn ?? string.Empty).ToHashSet(StringComparer.Ordinal);
        foreach (var missing in truthConnects.Except(openedAfter, StringComparer.Ordinal))
        {
            problems.Add($"接続 {missing} が開いた事実がない");
        }

        foreach (var extra in openedAfter.Except(truthConnects, StringComparer.Ordinal))
        {
            problems.Add($"真実の記録にない接続の事実：{extra}");
        }

        var closedAppIds = facts.OfType<ConnectionFact>().Where(c => c.Seq > factStart && c.Event == ConnectionEvent.Closed)
            .Select(c => c.AppId ?? (connections.TryGetValue(c.Connection, out var o) ? o.AppId : null)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var gone in truth.Where(e => e.Kind == "disconnect").Select(e => e.Conn ?? string.Empty).Where(c => !closedAppIds.Contains(c)))
        {
            problems.Add($"接続 {gone} が閉じた事実がない");
        }

        var details = new JsonObject
        {
            ["truth_events"] = counted,
            ["facts_matched"] = used.Count,
            ["facts_considered"] = messages.Count,
            ["connections"] = truthConnects.Count,
        };
        return (problems, details);
    }

    private static string Excerpt(string text) => text.Length > 120 ? text[..120] + "…" : text;

    /// <summary>
    /// 題材が受け取った値と、送るように渡した値が同じか。数は倍精度の値で比べる（JavaScript の題材では、9007199254740993 と 9007199254740992 は同じ数として届く）。
    /// </summary>
    public static bool SameAsReceived(JsonNode? received, JsonNode? sent)
    {
        switch (received, sent)
        {
            case (null, null):
                return true;
            case (JsonArray a, JsonArray b):
                return a.Count == b.Count && a.Zip(b).All(p => SameAsReceived(p.First, p.Second));
            case (JsonObject a, JsonObject b):
                return a.Count == b.Count && a.All(p => b.TryGetPropertyValue(p.Key, out var other) && SameAsReceived(p.Value, other));
            case (JsonValue a, JsonValue b) when a.GetValueKind() == System.Text.Json.JsonValueKind.Number && b.GetValueKind() == System.Text.Json.JsonValueKind.Number:
                return NumberOf(a).Equals(NumberOf(b));
            default:
                return FactJson.Same(received, sent);
        }
    }

    /// <summary>JSON の数を倍精度の値にする（int で作った値も、読んだ値も）。</summary>
    private static double NumberOf(JsonValue value) => double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>事実の中身と真実の記録の中身が、正規化した上で同じか（大きすぎて事実に入らない中身も、ハッシュで比べる）。</summary>
    private static bool SamePayload(MessageFact fact, JsonNode? truth) => fact.PayloadSha256 == FactJson.Sha256(truth);

    // ---- 操作の正しさ ----

    /// <summary>キットの入力の一覧（不正な型、null、非常に長い値、制御文字を含む値など）。</summary>
    public static IReadOnlyList<(string Label, JsonArray Payload)> InputBattery() =>
    [
        ("null", new JsonArray((JsonNode?)null)),
        ("empty_string", new JsonArray(JsonValue.Create(string.Empty))),
        ("object_with_null", new JsonArray(new JsonObject { ["a"] = null, ["b"] = new JsonArray() })),
        ("fraction", new JsonArray(JsonValue.Create(1.5))),
        ("zero", new JsonArray(JsonValue.Create(0))),
        ("negative", new JsonArray(JsonValue.Create(-1))),
        ("huge_number", new JsonArray(JsonNode.Parse("1e21"))),
        ("unsafe_integer", new JsonArray(JsonNode.Parse("9007199254740993"))),
        ("long_string", new JsonArray(JsonValue.Create(new string('x', 10_000)))),
        ("control_chars", new JsonArray(JsonValue.Create("ctl\u0000\u0001\u001f\u007f"))),
        ("unicode", new JsonArray(JsonValue.Create("漢字 😀 \u2028 \u2029"))),
        ("quotes", new JsonArray(JsonValue.Create("\"quoted\" and \\ backslash"))),
        ("booleans", new JsonArray(JsonValue.Create(true), JsonValue.Create(false))),
        ("empty_array", new JsonArray(new JsonArray())),
        ("empty_object", new JsonArray(new JsonObject())),
        ("deep", new JsonArray(JsonNode.Parse("""{"nested":{"deep":[1,[2,[3,{"k":"v"}]]]}}"""))),
        ("proto_key", new JsonArray(JsonNode.Parse("""{"__proto__":{"x":1}}"""))),
        ("no_args", new JsonArray()),
    ];

    /// <summary>
    /// 操作の正しさ：キットの入力の一覧をドライバで送り、題材が受け取ったもの（真実の記録）と比べる。送ったと報告したものはそのまま届き、
    /// 届けられないものは「送れない」と報告し、黙って変えたものがないこと。壊れた形（ops.raw）は、基盤の生の記録で、そのまま転送されたかを見る。
    /// </summary>
    public async Task<KitCheckResult> OperationAsync(KitSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        _log("  操作の正しさ");
        var platform = session.Platform;
        var driver = platform.Driver;
        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        var headers = await platform.Foundation.BrowserLikeHeadersAsync(cancellationToken).ConfigureAwait(false);
        var user = new DriverUser("kit-op");
        var opened = await driver.OpenAsync(user, new OpenOptions(Headers: headers, Timeout: TimeSpan.FromSeconds(15)), cancellationToken).ConfigureAwait(false);
        var problems = new List<string>();
        var rows = new JsonArray();
        var notSendable = 0;
        foreach (var (label, payload) in InputBattery())
        {
            var truthBefore = TruthLog.LastSeq(session.TruthPath);
            var sent = await driver.SendAsync(user, new DriverInput(MessageChannel.Event, session.Subject.ProbeEvent, payload.DeepClone()), cancellationToken).ConfigureAwait(false);
            TruthEvent? received = null;
            for (var wait = 0; wait < 20 && received == null; wait++)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                received = TruthLog.Read(session.TruthPath, truthBefore).FirstOrDefault(e => e.Kind == "recv" && e.Name == session.Subject.ProbeEvent && e.Conn == opened.AppId);
            }

            var row = new JsonObject { ["input"] = label, ["status"] = sent.Status.ToString(), ["received"] = received != null };
            if (sent.Status == SendStatus.Sent)
            {
                if (received == null)
                {
                    problems.Add($"{label}：送ったと報告したが、題材に届いていない");
                }
                else if (!SameAsReceived(received.Payload, payload))
                {
                    problems.Add($"{label}：直して送った（送るように渡した {Excerpt(FactJson.Canonical(payload))}、題材が受け取った {Excerpt(FactJson.Canonical(received.Payload))}）");
                }
            }
            else
            {
                notSendable++;
                if (received != null)
                {
                    problems.Add($"{label}：送れないと報告したが、題材に届いた");
                }
            }

            rows.Add(row);
        }

        // 壊れた形（ops.raw）：ドライバが作る壊れた形を送り、基盤の生の記録でそのまま転送されたかを見る
        var raw = new JsonArray();
        if (driver.Declaration.Has(DriverCapabilities.OpsRaw))
        {
            var attacker = new DriverUser("kit-raw", DriverUser.Attacker);
            await driver.OpenAsync(attacker, new OpenOptions(Headers: headers, Raw: true), cancellationToken).ConfigureAwait(false);
            foreach (var malformed in driver.MalformedInputs(session.Subject.ProbeEvent, new JsonArray(new JsonObject { ["kit"] = 1 })))
            {
                if (malformed.Raw.Text is not { } text)
                {
                    continue;
                }

                var before = platform.Foundation.TrafficSeq();
                var sent = await driver.SendAsync(attacker, new DriverInput(MessageChannel.Frame, null, null, Raw: malformed.Raw), cancellationToken).ConfigureAwait(false);
                await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                var forwarded = platform.Foundation.ForwardedToApp(text.Length > 200 ? text[..200] : text, before);
                raw.Add(new JsonObject { ["mutation"] = malformed.Mutation, ["status"] = sent.Status.ToString(), ["forwarded"] = forwarded });
                if (sent.Status == SendStatus.Sent && !forwarded)
                {
                    problems.Add($"壊れた形 {malformed.Mutation}：送ったと報告したが、基盤の記録に転送された形がない");
                }

                if (sent.Status != SendStatus.Sent)
                {
                    // つなぎ直して続ける（サーバーが切ることがある）
                    await driver.OpenAsync(attacker, new OpenOptions(Headers: headers, Raw: true), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await driver.CloseAsync(user, true, cancellationToken).ConfigureAwait(false);
        var details = new JsonObject { ["inputs"] = rows, ["raw"] = raw, ["not_sendable"] = notSendable };
        return new KitCheckResult("operation", Name(session.Subject), session.Variant, problems.Count == 0 ? KitCheckResult.Passed : KitCheckResult.Failed,
            problems.Count == 0 ? $"入力 {rows.Count} 通りがそのまま届いた（送れないと報告 {notSendable}）。壊れた形 {raw.Count} 通り" : $"問題 {problems.Count} 件",
            problems, details);
    }

    // ---- 制御の正しさ ----

    /// <summary>
    /// 制御の正しさ：試行の回数（Trials）のすべてで、リセット後の状態のハッシュが一致し（以前の利用者がつなぎ直さない）、完了待ちの後に出来事が出ず、
    /// 時計を止めている間にタイマーが動かず（進めれば動き）、同じ種で同じ乱数が出ること。宣言していない制御は対象外にする。
    /// </summary>
    public async Task<KitCheckResult> ControlAsync(KitSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var trials = Math.Max(1, _options.Trials);
        _log($"  制御の正しさ（{trials} 回ずつ）");
        var platform = session.Platform;
        var driver = platform.Driver;
        var problems = new List<string>();
        var details = new JsonObject();

        // リセット
        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        var initial = await StateMarkAsync(session, cancellationToken).ConfigureAwait(false);
        var resetFailures = 0;
        for (var i = 0; i < trials; i++)
        {
            // 状態を変えてから（題材の始めのシナリオ：利用者をつなぎ、対局を始める）、リセットする
            await RunScenarioAsync(session, session.Subject.StartScenario, cancellationToken, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["run"] = JsonValue.Create("reset" + i.ToString(CultureInfo.InvariantCulture)) }).ConfigureAwait(false);
            var beforeReset = TruthLog.LastSeq(session.TruthPath);
            await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
            await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            var after = await StateMarkAsync(session, cancellationToken).ConfigureAwait(false);

            // 以前の利用者のつなぎ直し：リセットで題材が起動し直した後の接続（つなぎ直しはドライバのリセットの中で起きることがあるので、リセットの前から読む）
            var reconnected = LeftoverConnections(TruthLog.Read(session.TruthPath, beforeReset));
            if (after != initial || reconnected > 0)
            {
                resetFailures++;
                problems.Add($"リセット {i + 1} 回目：{(after != initial ? "状態のハッシュが初期と違う" : string.Empty)}{(reconnected > 0 ? $"リセットの後に以前の利用者が {reconnected} 件つなぎ直した" : string.Empty)}");
            }
        }

        details["reset"] = new JsonObject { ["trials"] = trials, ["failures"] = resetFailures };

        // 完了待ち（control.settle）
        if (driver.Declaration.Has(DriverCapabilities.ControlSettle))
        {
            var failures = 0;
            var done = 0;
            while (done < trials)
            {
                await StartGameAsync(session, cancellationToken).ConfigureAwait(false);
                for (var trick = 0; trick < 3 && done < trials; trick++, done++)
                {
                    await PlayMovesAsync(session, 2, done, cancellationToken).ConfigureAwait(false);
                    await driver.SettleAsync(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                    await StateMarkAsync(session, cancellationToken).ConfigureAwait(false);
                    var mark = TruthLog.LastSeq(session.TruthPath);
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    var late = TruthLog.Read(session.TruthPath, mark).Where(e => e.Kind == "send" || (e.Kind == "timer" && e.Data["action"]?.ToString() == "fire")).ToList();
                    if (late.Count > 0)
                    {
                        failures++;
                        problems.Add($"完了待ち {done + 1} 回目：完了待ちが返った後に、題材の出来事が {late.Count} 件（{late[0].Kind} {late[0].Name ?? late[0].Data["id"]?.ToString()}）");
                    }
                }
            }

            details["settle"] = new JsonObject { ["trials"] = trials, ["failures"] = failures };
        }
        else
        {
            details["settle"] = "対象外（control.settle を宣言していない）";
        }

        // 時計（control.clock）
        if (driver.Declaration.Has(DriverCapabilities.ControlClock))
        {
            var failures = 0;
            var done = 0;
            while (done < trials)
            {
                await StartGameAsync(session, cancellationToken).ConfigureAwait(false);
                for (var trick = 0; trick < 3 && done < trials; trick++, done++)
                {
                    await driver.ClockAsync(new ClockCommand("freeze"), cancellationToken).ConfigureAwait(false);
                    var mark = TruthLog.LastSeq(session.TruthPath);
                    await PlayMovesAsync(session, 2, 1000 + done, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                    var events = TruthLog.Read(session.TruthPath, mark);
                    var set = events.Where(e => e.Kind == "timer" && e.Data["action"]?.ToString() == "set" && (e.Data["delay_ms"]?.GetValue<long>() ?? long.MaxValue) < 1000).Select(e => e.Data["id"]?.ToString()).OfType<string>().ToHashSet(StringComparer.Ordinal);
                    var firedWhileFrozen = events.Count(e => e.Kind == "timer" && e.Data["action"]?.ToString() == "fire" && set.Contains(e.Data["id"]?.ToString() ?? string.Empty));
                    await driver.ClockAsync(new ClockCommand("advance", 1000), cancellationToken).ConfigureAwait(false);
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    var firedAfterAdvance = TruthLog.Read(session.TruthPath, mark).Count(e => e.Kind == "timer" && e.Data["action"]?.ToString() == "fire" && set.Contains(e.Data["id"]?.ToString() ?? string.Empty));
                    await driver.ClockAsync(new ClockCommand("resume"), cancellationToken).ConfigureAwait(false);
                    if (set.Count == 0 || firedWhileFrozen > 0 || firedAfterAdvance < set.Count)
                    {
                        failures++;
                        problems.Add($"時計 {done + 1} 回目：短いタイマー {set.Count} 件、止めている間に動いた {firedWhileFrozen} 件、進めた後に動いた {firedAfterAdvance} 件");
                    }

                    await driver.SettleAsync(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }
            }

            details["clock"] = new JsonObject { ["trials"] = trials, ["failures"] = failures };
        }
        else
        {
            details["clock"] = "対象外（control.clock を宣言していない）";
        }

        // 乱数の種（control.seed）
        if (driver.Declaration.Has(DriverCapabilities.ControlSeed))
        {
            var failures = 0;
            for (var i = 0; i < trials; i++)
            {
                var seed = "kit-seed-" + i.ToString(CultureInfo.InvariantCulture);
                var first = await DeckWithSeedAsync(session, seed, cancellationToken).ConfigureAwait(false);
                var second = await DeckWithSeedAsync(session, seed, cancellationToken).ConfigureAwait(false);
                if (first == null || first != second)
                {
                    failures++;
                    problems.Add($"乱数の種 {i + 1} 回目：同じ種で、山札が{(first == null ? "引かれなかった" : "違った")}");
                }
            }

            details["seed"] = new JsonObject { ["trials"] = trials, ["failures"] = failures };
        }
        else
        {
            details["seed"] = "対象外（control.seed を宣言していない）";
        }

        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        return new KitCheckResult("control", Name(session.Subject), session.Variant, problems.Count == 0 ? KitCheckResult.Passed : KitCheckResult.Failed,
            problems.Count == 0 ? $"リセット、完了待ち、時計、乱数の種を {trials} 回ずつ試し、すべて期待どおり" : $"問題 {problems.Count} 件",
            problems.Take(50).ToList(), details);
    }

    /// <summary>
    /// リセットの間とその後の真実の記録から、以前の利用者のつなぎ直しを数える：題材が起動し直した（最後の start の）後の接続。
    /// 題材が起動し直さなかったときは、リセットの間の接続をすべて数える（テストから呼ぶ）。
    /// </summary>
    public static int LeftoverConnections(IReadOnlyList<TruthEvent> sinceBeforeReset)
    {
        ArgumentNullException.ThrowIfNull(sinceBeforeReset);
        var lastStart = sinceBeforeReset.LastOrDefault(e => e.Kind == "start");
        var from = lastStart?.Seq ?? 0;
        return sinceBeforeReset.Count(e => e.Kind == "connect" && e.Seq > from);
    }

    private static async Task StartGameAsync(KitSession session, CancellationToken cancellationToken)
    {
        await session.Platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        await RunScenarioAsync(session, session.Subject.StartScenario, cancellationToken).ConfigureAwait(false);
    }

    private static async Task PlayMovesAsync(KitSession session, int moves, int seed, CancellationToken cancellationToken)
    {
        var protocol = BotProtocolLoader.Load(session.Platform.Workspace);
        await session.Platform.Driver.PlayBotAsync(DriverUser.Honest, new JsonObject
        {
            ["users"] = new JsonArray(session.Subject.Players.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            ["protocol"] = protocol,
            ["policy"] = "random",
            ["seed"] = seed,
            ["max_moves"] = moves,
            ["timeout_ms"] = 30000,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> DeckWithSeedAsync(KitSession session, string seed, CancellationToken cancellationToken)
    {
        await session.Platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        await session.Platform.Driver.SeedAsync(seed, 0, cancellationToken).ConfigureAwait(false);
        var mark = TruthLog.LastSeq(session.TruthPath);
        await RunScenarioAsync(session, session.Subject.StartScenario, cancellationToken).ConfigureAwait(false);
        var deck = TruthLog.Read(session.TruthPath, mark).FirstOrDefault(e => e.Kind == "random" && e.Data["source"]?.ToString() == session.Subject.SeedSource);
        await session.Platform.Driver.SeedAsync(null, 0, cancellationToken).ConfigureAwait(false);
        return deck == null ? null : FactJson.Canonical(deck.Data["values"]);
    }

    // ---- 壊す確認 ----

    /// <summary>壊す確認：題材に、プロトコルにない形の枠、応答しない状態、落ちる、を起こし、ドライバが決めた時間（10 秒）の内に報告すること。</summary>
    public async Task<KitCheckResult> BreakageAsync(KitSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        _log("  壊す確認");
        var platform = session.Platform;
        var driver = platform.Driver;
        var foundation = platform.Foundation;
        var problems = new List<string>();
        var details = new JsonObject();
        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);

        // 知らない種類の通信：読めなかったもの（か、決まりに合わない送受信）として報告する
        var user = new DriverUser("kit-break");
        var opened = await driver.OpenAsync(user, new OpenOptions(Timeout: TimeSpan.FromSeconds(15)), cancellationToken).ConfigureAwait(false);
        var factStart = LastFactSeq(driver);
        var (status, _) = await foundation.RequestAppAsync(session.Subject.ControlPort, "POST", "/kit/unknown", new JsonObject { ["conn"] = opened.AppId }.ToJsonString(), cancellationToken).ConfigureAwait(false);
        await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        var after = driver.Facts(factStart);
        var reported = after.OfType<UnreadableFact>().Count() + after.Messages().Count(m => !m.Valid && m.Direction == MessageDirection.FromApp);
        details["unknown"] = new JsonObject { ["control_status"] = status, ["reported"] = reported };
        if (status != 200 || reported == 0)
        {
            problems.Add(status != 200 ? $"知らない種類の通信を起こせない（{status}）" : "知らない種類の通信を、読めなかったものとして報告していない");
        }

        // 応答しない
        await foundation.RequestAppAsync(session.Subject.ControlPort, "POST", "/kit/hang", new JsonObject { ["ms"] = 9000 }.ToJsonString(), cancellationToken).ConfigureAwait(false);
        var hangDetected = await WithinAsync(async () => !(await driver.HealthAsync(cancellationToken).ConfigureAwait(false)).Healthy, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        details["hang"] = hangDetected;
        if (!hangDetected)
        {
            problems.Add("題材が応答しないのに、健康と報告した");
        }

        await Task.Delay(TimeSpan.FromSeconds(9), cancellationToken).ConfigureAwait(false);

        // 落ちる
        await foundation.RequestAppAsync(session.Subject.ControlPort, "POST", "/kit/crash", "{}", cancellationToken).ConfigureAwait(false);
        var crashDetected = await WithinAsync(async () =>
        {
            var health = await driver.HealthAsync(cancellationToken).ConfigureAwait(false);
            return !health.Healthy || !health.Responded;
        }, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        var running = (await foundation.AppStateAsync(cancellationToken).ConfigureAwait(false)).Running;
        details["crash"] = new JsonObject { ["reported"] = crashDetected, ["app_running"] = running };
        if (!crashDetected)
        {
            problems.Add("題材が落ちたのに、健康と報告した");
        }

        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        return new KitCheckResult("breakage", Name(session.Subject), session.Variant, problems.Count == 0 ? KitCheckResult.Passed : KitCheckResult.Failed,
            problems.Count == 0 ? "知らない種類の通信、応答しない、落ちる、のすべてを時間内に報告した" : $"問題 {problems.Count} 件",
            problems, details);
    }

    private static async Task<bool> WithinAsync(Func<Task<bool>> condition, TimeSpan limit, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + limit;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (await condition().ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (Exception e) when (e is CustosException or TimeoutException)
            {
                // 答えないことも、応答しないことの報告として扱う
                return true;
            }

            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    // ---- 十分さ ----

    /// <summary>宣言した能力で対象にできる穴と、外す穴。</summary>
    public static (IReadOnlyList<KitHole> Covered, IReadOnlyList<KitHole> Excluded) SplitHoles(KitSubject subject, DriverDeclaration declared)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(declared);
        var covered = subject.Holes.Where(h => h.Needs.All(declared.Has)).ToList();
        return (covered, subject.Holes.Except(covered).ToList());
    }

    /// <summary>
    /// 十分さ（穴なしの版）：宣言した能力に対応する穴の判定器を穴なしの版で動かし、所見が出ないこと（誤った事実がないこと）。
    /// 宣言していない能力の穴は対象から外し、外したことを書く。
    /// </summary>
    public async Task<KitCheckResult> SufficiencyBaselineAsync(KitSession noHole, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(noHole);
        _log("  十分さ（穴なしの版）");
        var subject = noHole.Subject;
        var declared = noHole.Platform.Driver.Declaration;
        var (covered, excluded) = SplitHoles(subject, declared);
        var probes = covered.Select(h => h.Probe).Distinct(StringComparer.Ordinal).ToList();
        var falsePositives = new List<string>();
        foreach (var probe in probes)
        {
            var findings = await ProbeAsync(noHole, probe, cancellationToken).ConfigureAwait(false);
            falsePositives.AddRange(findings.Where(f => covered.Any(h => h.Judge == f.Judge && h.Rule == f.Rule)).Select(f => $"{f.Judge}:{f.Rule} {f.Summary}"));
        }

        return new KitCheckResult("sufficiency", Name(subject), noHole.Variant, falsePositives.Count == 0 ? KitCheckResult.Passed : KitCheckResult.Failed,
            falsePositives.Count == 0 ? $"穴なしの版で、穴の判定器（{string.Join("、", probes)}）は反応しなかった" : $"穴なしの版で所見が {falsePositives.Count} 件（誤った事実の疑い）",
            falsePositives.Take(20).ToList(),
            new JsonObject { ["excluded_holes"] = new JsonArray(excluded.Select(h => (JsonNode?)JsonValue.Create($"{HoleLabel(subject, h)}（{string.Join(",", h.Needs.Where(n => !declared.Has(n)))} を宣言していない）")).ToArray()) });
    }

    /// <summary>十分さ（穴入りの版）：対象の穴ごとに、穴入りの版を起動し、その穴の判定器が見つけること。</summary>
    public async Task<IReadOnlyList<KitCheckResult>> SufficiencyHolesAsync(KitSubject subject, DriverDeclaration declared, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(declared);
        var (covered, excluded) = SplitHoles(subject, declared);
        var results = new List<KitCheckResult>();
        foreach (var hole in covered)
        {
            _log($"  十分さ（穴入りの版 {HoleLabel(subject, hole)}）");
            KitCheckResult result;
            try
            {
                await using var session = await _environment.StartAsync(subject, hole.Id, "test", new Dictionary<string, string>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
                var findings = await ProbeAsync(session, hole.Probe, cancellationToken).ConfigureAwait(false);
                var found = findings.Any(f => f.Judge == hole.Judge && f.Rule == hole.Rule);
                result = new KitCheckResult("sufficiency", Name(subject), HoleLabel(subject, hole) + "/test", found ? KitCheckResult.Passed : KitCheckResult.Failed,
                    found ? $"穴 {HoleLabel(subject, hole)} を {hole.Judge}:{hole.Rule} が見つけた" : $"穴 {HoleLabel(subject, hole)} を {hole.Judge}:{hole.Rule} が見つけられない（判定器に要る事実が足りない）",
                    found ? [] : [$"{HoleLabel(subject, hole)}：{hole.Judge}:{hole.Rule} の所見がない（所見 {findings.Count} 件：{string.Join("、", findings.Select(f => f.Judge + ":" + f.Rule).Distinct(StringComparer.Ordinal).Take(10))}）"], null);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                result = new KitCheckResult("sufficiency", Name(subject), HoleLabel(subject, hole) + "/test", KitCheckResult.Failed, $"検査を実行できませんでした：{e.GetType().Name}: {e.Message}", [$"{e.GetType().Name}: {e.Message}"], null);
            }

            results.Add(result);
        }

        foreach (var hole in excluded)
        {
            results.Add(new KitCheckResult("sufficiency", Name(subject), HoleLabel(subject, hole) + "/test", KitCheckResult.Skipped,
                $"穴 {HoleLabel(subject, hole)} は対象外（能力 {string.Join(",", hole.Needs.Where(n => !declared.Has(n)))} を宣言していない）", [], null));
        }

        return results;
    }

    /// <summary>穴の名前（隠しの題材では、穴の ID を出さず、順番だけにする）。</summary>
    private static string HoleLabel(KitSubject subject, KitHole hole) => subject.Hidden ? "hidden-hole-" + (subject.Holes.ToList().IndexOf(hole) + 1).ToString(CultureInfo.InvariantCulture) : hole.Id;

    private async Task<IReadOnlyList<Finding>> ProbeAsync(KitSession session, string probe, CancellationToken cancellationToken)
    {
        var platform = session.Platform;
        await platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        return probe switch
        {
            "fuzz" => await new EventFuzzer(platform, session.Run, 1, _log).RunAsync([], 1, cancellationToken).ConfigureAwait(false),
            "security" => await new SecurityProber(platform, session.Run, _log).RunAsync(cancellationToken).ConfigureAwait(false),
            "phase" => await new PhaseProber(platform, session.Run, _log).RunAsync(cancellationToken).ConfigureAwait(false),
            "game" => (await new BotPlayRunner(platform, session.Run, _log).RunAsync(2, 1, true, cancellationToken).ConfigureAwait(false)).Findings,
            _ => throw new CustosException($"知らない検査です：{probe}（fuzz、security、phase、game）"),
        };
    }

    // ---- 本番との一致 ----

    /// <summary>
    /// 本番との一致：同じシナリオで、本番用ビルドとテスト用ビルドの真実の記録が、宣言した非決定の部分を除いて一致すること。
    /// あわせて、本番用ビルドでアプリの中の部品が応答しないこと、ドライバのコードが真実の記録の名前や置き場所を参照していないことを確かめる。
    /// </summary>
    public async Task<KitCheckResult> ParityAsync(KitSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var problems = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["KIT_SEED"] = "kit-parity" };
        List<string> production;
        await using (var session = await _environment.StartAsync(subject, null, "production", env, cancellationToken).ConfigureAwait(false))
        {
            production = await ParityTraceAsync(session, cancellationToken).ConfigureAwait(false);
            foreach (var endpoint in session.Platform.Driver.Declaration.Deployment.InAppEndpoints ?? [])
            {
                var parts = endpoint.Split(' ', 2);
                if (parts.Length != 2)
                {
                    continue;
                }

                var (status, _) = await session.Platform.Foundation.RequestAppAsync(session.Platform.Config.App.TestApiPort, parts[0], parts[1], parts[0] == "POST" ? "{}" : null, cancellationToken).ConfigureAwait(false);
                if (status is >= 200 and < 300)
                {
                    problems.Add($"本番用ビルドで、アプリの中の部品が応答した（{endpoint} → {status}）");
                }
            }
        }

        List<string> test;
        await using (var session = await _environment.StartAsync(subject, null, "test", env, cancellationToken).ConfigureAwait(false))
        {
            test = await ParityTraceAsync(session, cancellationToken).ConfigureAwait(false);
        }

        var diff = 0;
        for (var i = 0; i < Math.Max(production.Count, test.Count); i++)
        {
            var a = i < production.Count ? production[i] : "（なし）";
            var b = i < test.Count ? test[i] : "（なし）";
            if (a != b)
            {
                diff++;
                if (diff <= 10)
                {
                    problems.Add($"真実の記録の {i + 1} 件目が違う：本番用ビルド {Excerpt(a)}／テスト用ビルド {Excerpt(b)}");
                }
            }
        }

        // ドライバのコードが、真実の記録の名前や置き場所を参照していない
        var driverDir = Path.Combine(_frameworkRepo, "drivers", subject.Driver);
        foreach (var file in Directory.Exists(driverDir) ? Directory.EnumerateFiles(driverDir, "*", SearchOption.AllDirectories) : [])
        {
            var relative = Path.GetRelativePath(driverDir, file).Replace('\\', '/');
            if (relative.Split('/').Any(p => p is "node_modules" or "bin" or "obj") || new FileInfo(file).Length > 2_000_000)
            {
                continue;
            }

            var text = File.ReadAllText(file);
            foreach (var word in new[] { "KIT_TRUTH_PATH", "truth.jsonl", "kit-truth" })
            {
                if (text.Contains(word, StringComparison.Ordinal))
                {
                    problems.Add($"ドライバのコードが真実の記録を参照している：{relative}（{word}）");
                }
            }
        }

        return new KitCheckResult("parity", Name(subject), "production~test", problems.Count == 0 ? KitCheckResult.Passed : KitCheckResult.Failed,
            problems.Count == 0 ? $"本番用ビルドとテスト用ビルドの真実の記録 {test.Count} 件が一致し、本番用ビルドに部品が残っていない" : $"問題 {problems.Count} 件（違う件 {diff}）",
            problems, new JsonObject { ["production_events"] = production.Count, ["test_events"] = test.Count });
    }

    /// <summary>真実の記録の、比べる形（接続ごとに出てきた順の番号、受け取った・送った・返した、名前、非決定の部分を伏せた中身）。</summary>
    private static async Task<List<string>> ParityTraceAsync(KitSession session, CancellationToken cancellationToken)
    {
        await session.Platform.ResetAsync("initial", false, cancellationToken).ConfigureAwait(false);
        var start = TruthLog.LastSeq(session.TruthPath);
        foreach (var scenario in session.Subject.Observe)
        {
            await RunScenarioAsync(session, scenario, cancellationToken, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["run"] = JsonValue.Create("parity") }).ConfigureAwait(false);
        }

        await session.Platform.SettleAsync(TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        await StateMarkAsync(session, cancellationToken).ConfigureAwait(false);
        return Normalize(TruthLog.Read(session.TruthPath, start), session.Subject.NondeterministicPaths);
    }

    /// <summary>本番との一致で比べる形にする（テストから呼ぶ）。接続ごとに順に並べ、接続は出てきた順の番号にする。</summary>
    public static List<string> Normalize(IReadOnlyList<TruthEvent> events, IReadOnlyList<string> maskPaths)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(maskPaths);
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in events.Where(e => e.Kind == "connect"))
        {
            order.TryAdd(e.Conn ?? string.Empty, order.Count + 1);
        }

        var lines = new List<string>();
        foreach (var group in events.Where(e => e.Kind is "recv" or "send" or "reply").GroupBy(e => order.TryGetValue(e.Conn ?? string.Empty, out var n) ? n : 0).OrderBy(g => g.Key))
        {
            foreach (var e in group)
            {
                var payload = ReplaceConnections(e.Payload?.DeepClone(), order);
                foreach (var argument in (payload as JsonArray ?? []).OfType<JsonObject>())
                {
                    foreach (var mask in maskPaths)
                    {
                        Mask(argument, mask);
                    }
                }

                lines.Add($"#{group.Key} {e.Kind} {e.Name} {FactJson.Canonical(payload)}");
            }
        }

        return lines;
    }

    /// <summary>
    /// 中身の中の、接続の識別子と同じ文字列の値を、接続の出てきた順の番号（&lt;conn#N&gt;）にする。接続の識別子は接続ごとの乱数で、
    /// 題材がそれを中身に入れて送る（利用者の ID として使うなど）と、本番用ビルドとテスト用ビルドで必ず違うため。
    /// </summary>
    private static JsonNode? ReplaceConnections(JsonNode? node, IReadOnlyDictionary<string, int> order)
    {
        switch (node)
        {
            case JsonValue value when value.TryGetValue<string>(out var text) && order.TryGetValue(text, out var n):
                return JsonValue.Create("<conn#" + n.ToString(CultureInfo.InvariantCulture) + ">");
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    array[i] = ReplaceConnections(array[i]?.DeepClone(), order);
                }

                return array;
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    obj[key] = ReplaceConnections(obj[key]?.DeepClone(), order);
                }

                return obj;
            default:
                return node;
        }
    }

    private static void Mask(JsonObject root, string path)
    {
        // $.a.b の形だけ（配列の路は使わない）
        var parts = path.TrimStart('$').TrimStart('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        JsonObject? current = root;
        for (var i = 0; i < parts.Length - 1 && current != null; i++)
        {
            current = current[parts[i]] as JsonObject;
        }

        if (current != null && parts.Length > 0 && current.ContainsKey(parts[^1]))
        {
            current[parts[^1]] = "<masked>";
        }
    }
}
