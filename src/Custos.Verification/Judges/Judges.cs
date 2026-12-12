using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Custos.Core.Config;
using Custos.Core.Conformance;
using Custos.Core.Facts;
using Custos.Core.Judging;
using Custos.Core.Util;
using Custos.Verification.State;

namespace Custos.Verification.Judges;

/// <summary>
/// 設定不要の汎用判定（設計書 第12.3節）：クラッシュ（コンテナの終了・再起動）とハング（応答しない）。
/// </summary>
public sealed class AppHealthJudge : IJudge
{
    /// <inheritdoc />
    public string Name => "app_health";

    /// <inheritdoc />
    public async Task<JudgeReport> JudgeAsync(JudgeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stopwatch = Stopwatch.StartNew();
        var findings = new List<Finding>();
        var state = await context.Foundation.AppStateAsync(cancellationToken).ConfigureAwait(false);
        var evidence = context.Write("app-state", new JsonObject
        {
            ["running"] = state.Running,
            ["status"] = state.Status,
            ["exit_code"] = state.ExitCode,
            ["started_at"] = state.StartedAt,
            ["restart_count"] = state.RestartCount,
            ["oom_killed"] = state.OomKilled,
        });
        var running = state.Running;
        var started = state.StartedAt;
        if (!running)
        {
            findings.Add(Finding.Create(Name, "crash", Severity.Critical, 1, "server_down", $"アプリのコンテナが止まっています（終了コード {state.ExitCode}）", null, [Report.Evidence(context, "コンテナの状態", evidence)], "container-exited"));
        }
        else if (context.Baseline.AppStartedAt != null && started != context.Baseline.AppStartedAt)
        {
            findings.Add(Finding.Create(Name, "restart", Severity.Critical, 1, "server_down", "判定の間に、アプリのコンテナが再起動しました（クラッシュの疑い）", null, [Report.Evidence(context, "コンテナの状態", evidence)], "container-restarted"));
        }

        if (running)
        {
            // ハング：応答までの時間（イベントループの遅れの、外からの近似）。ドライバの健康の確認（Socket.IO なら握手）にかかる時間で測る
            var latencies = new JsonArray();
            var slow = 0;
            for (var i = 0; i < 5; i++)
            {
                var probe = Stopwatch.StartNew();
                bool responded;
                try
                {
                    responded = (await context.Driver.HealthAsync(cancellationToken).ConfigureAwait(false)).Responded;
                }
                catch (CustosException)
                {
                    responded = false;
                }

                var ms = probe.Elapsed.TotalMilliseconds;
                latencies.Add(Math.Round(ms, 1));
                if (!responded || ms > 2000)
                {
                    slow++;
                }
            }

            if (slow >= 3)
            {
                var path = context.Write("hang-probe", latencies);
                findings.Add(Finding.Create(Name, "hang", Severity.Critical, 1, "server_down", $"アプリが応答しない、または応答が遅い（5回中 {slow} 回が2秒超か失敗）", null, [Report.Evidence(context, "応答時間", path)], "hang"));
            }
        }

        return Report.Of(Name, findings, stopwatch);
    }
}

/// <summary>
/// 例外のログ（設計書 第12.3節）。基準より後のアプリのログから、処理されない例外とエラーの行を探す。
/// 処理されない例外（TypeError など）は機械判定（段階1）、それ以外のエラーの行は候補（段階2）。
/// </summary>
public sealed partial class LogJudge : IJudge
{
    [GeneratedRegex(@"(Unhandled|uncaught|UnhandledPromiseRejection|TypeError|ReferenceError|RangeError|SyntaxError|FATAL|Segmentation fault|ERR_[A-Z_]+|command exited \(\d+\))", RegexOptions.IgnoreCase)]
    private static partial Regex FatalPattern();

    [GeneratedRegex(@"(Unhandled|uncaught|UnhandledPromiseRejection|FATAL|Segmentation fault|command exited \(\d+\))", RegexOptions.IgnoreCase)]
    private static partial Regex CrashPattern();

    [GeneratedRegex(@"\[ERROR\]|\bError:", RegexOptions.None)]
    private static partial Regex ErrorPattern();

    /// <inheritdoc />
    public string Name => "logs";

    /// <inheritdoc />
    public async Task<JudgeReport> JudgeAsync(JudgeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stopwatch = Stopwatch.StartNew();
        var logs = await context.Foundation.AppLogsAsync(context.Baseline.At.AddSeconds(-1), cancellationToken).ConfigureAwait(false);
        var findings = new List<Finding>();
        var lines = logs.Split('\n');
        var fatal = new List<string>();
        var handled = new List<string>();
        var errors = new List<string>();
        foreach (var line in lines)
        {
            var text = StripTimestamp(line);
            if (FatalPattern().IsMatch(text))
            {
                // アプリのロガーが出した [ERROR] の行で、落ちた印がないもの：アプリが捕まえた例外（入力の検証の漏れ）
                if (text.Contains("[ERROR]", StringComparison.Ordinal) && !CrashPattern().IsMatch(text))
                {
                    handled.Add(text);
                }
                else
                {
                    fatal.Add(text);
                }
            }
            else if (ErrorPattern().IsMatch(text))
            {
                errors.Add(text);
            }
        }

        if (fatal.Count > 0 || errors.Count > 0 || handled.Count > 0)
        {
            var path = context.Run.WriteText($"evidence/log-errors-{Guid.NewGuid().ToString("N")[..8]}.txt", string.Join("\n", fatal.Concat(handled).Concat(errors).Take(500)));
            foreach (var group in handled.GroupBy(Signature, StringComparer.Ordinal).Take(20))
            {
                findings.Add(Finding.Create(Name, "handled_exception", Severity.Medium, 1, "input_validation", $"アプリが捕まえた例外のログ（プロセスは落ちていない）：{Short(group.First())}（{group.Count()} 回）", null, [Report.Evidence(context, "ログ", path)], group.Key));
            }

            foreach (var group in fatal.GroupBy(Signature, StringComparer.Ordinal).Take(20))
            {
                findings.Add(Finding.Create(Name, "unhandled_exception", Severity.Critical, 1, "crash", $"処理されない例外のログ：{Short(group.First())}（{group.Count()} 回）", null, [Report.Evidence(context, "ログ", path)], group.Key));
            }

            foreach (var group in errors.GroupBy(Signature, StringComparer.Ordinal).Take(20))
            {
                findings.Add(Finding.Create(Name, "error_log", Severity.Medium, 2, "error_log", $"エラーのログ：{Short(group.First())}（{group.Count()} 回）", null, [Report.Evidence(context, "ログ", path)], group.Key));
            }
        }

        return Report.Of(Name, findings, stopwatch);
    }

    private static string StripTimestamp(string line)
    {
        var space = line.IndexOf(' ', StringComparison.Ordinal);
        return space > 20 && char.IsDigit(line[0]) ? line[(space + 1)..] : line;
    }

    /// <summary>まとめるための署名（数字、ID、時刻を消す）。</summary>
    private static string Signature(string line)
    {
        var text = Regex.Replace(line, @"\[\d{4}-\d{2}-\d{2}T[^\]]+\]", string.Empty);
        text = Regex.Replace(text, @"[0-9a-f]{8,}|room-[A-Za-z0-9_-]+|[A-Za-z0-9_-]{20}", "<id>");
        text = Regex.Replace(text, @"\d+", "<n>");
        return text.Trim();
    }

    private static string Short(string text) => text.Length <= 160 ? text.Trim() : text.Trim()[..160] + "…";
}

/// <summary>
/// 不変条件（設計書 第18.4節、第26.3節）。違反している行を返す SQL を実行し、1行でもあれば違反。
/// sql はアプリの DB（読み取り専用）、sent_sql は送信された状態、cross_sql はその両方（写しの突き合わせ。第25.3節）。
/// </summary>
public sealed class InvariantJudge : IJudge
{
    /// <inheritdoc />
    public string Name => "invariants";

    /// <inheritdoc />
    public async Task<JudgeReport> JudgeAsync(JudgeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var invariants = context.Config.Invariants?.Invariants ?? [];
        if (invariants.Count == 0)
        {
            return Report.Skip(Name, "invariants.yaml がない");
        }

        var stopwatch = Stopwatch.StartNew();
        var findings = new List<Finding>();
        var needRecords = invariants.Any(i => i.Kind is InvariantKind.SentSql or InvariantKind.CrossSql);
        var needApp = invariants.Any(i => i.Kind is InvariantKind.Sql or InvariantKind.CrossSql);

        // 事実は、ほかの判定器と同じく、判定を始めた時点（baseline）より後のものだけを見る。
        // 0 から読むと、同じ検証環境で前に起きた違反（前のカナリアや校正用バグの分）が、後の判定にも数えられてしまう。
        // custos judge は --since がなければ RecordsSeq = 0（起動からの全部）を渡すので、その使い方は変わらない
        using var database = needRecords || needApp ? await RecordsDatabase.BuildAsync(context.Platform, context.Baseline.RecordsSeq, needApp, cancellationToken).ConfigureAwait(false) : null;
        var results = new JsonArray();
        foreach (var invariant in invariants)
        {
            if (invariant.Kind is InvariantKind.Delta or InvariantKind.Builtin || invariant.Query == null || database == null)
            {
                results.Add(new JsonObject { ["id"] = invariant.Id, ["skipped"] = invariant.Kind.ToString() });
                continue;
            }

            // 表名を修飾しなくても、SQLite は添付した app の表を探す（記録の表 sent・recv・acks・http と名前が重ならない限り）
            var sql = invariant.Query;
            try
            {
                var (columns, rows) = database.Query(sql);
                results.Add(new JsonObject { ["id"] = invariant.Id, ["violations"] = rows.Count });
                if (rows.Count > 0)
                {
                    var path = context.Write($"invariant-{invariant.Id}", new JsonObject
                    {
                        ["invariant"] = invariant.Id,
                        ["description"] = invariant.Description,
                        ["sql"] = invariant.Query,
                        ["columns"] = new JsonArray(columns.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
                        ["rows"] = new JsonArray(rows.Select(r => (JsonNode?)r.DeepClone()).ToArray()),
                    });
                    findings.Add(Finding.Create(Name, invariant.Id, invariant.Severity, invariant.Stage, invariant.Category ?? "invariant", $"不変条件 {invariant.Id} の違反（{rows.Count} 件）：{invariant.Description}", rows[0].ToJsonString(), [Report.Evidence(context, "違反した行", path)], invariant.Id));
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException e)
            {
                results.Add(new JsonObject { ["id"] = invariant.Id, ["error"] = e.Message });
                findings.Add(Finding.Create(Name, invariant.Id + ":error", Severity.High, 2, "judge_error", $"不変条件 {invariant.Id} の SQL を実行できません：{e.Message}", null, [], invariant.Id + ":error"));
            }
        }

        context.Write("invariants", results);
        return Report.Of(Name, findings, stopwatch);
    }
}

/// <summary>
/// 秘密の値の漏洩（設計書 第3.2節、第25.5節、第25.6節）。本人にだけ送ってよい値（再接続トークンなど）が、
/// 他の利用者への通信に現れたら漏洩とする。値は固有の文字列なので、一部やエンコードを変えたものも照合する。
/// 侵入のフラグ（サーバー上のファイル）が利用者側への通信に現れたら、侵入とする。
/// </summary>
public sealed class SecretLeakJudge : IJudge
{
    /// <inheritdoc />
    public string Name => "secret_leak";

    /// <inheritdoc />
    public async Task<JudgeReport> JudgeAsync(JudgeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var stopwatch = Stopwatch.StartNew();
        var findings = new List<Finding>();
        var keys = context.Config.State.Keys.Values
            .Where(k => k.Source is SqlSource && context.Config.Authority.Resolve(k.Name).Visibility is Visibility.Owner or Visibility.None)
            .Where(k => k.Type is StateType.Text or StateType.Id)
            .ToList();

        // 秘密の値の正解は DB から読む（管理側だけが持つ）
        var reader = new StateReader(context.Platform);
        var secrets = new List<(string Key, string Entity, string Value)>();
        foreach (var result in await reader.ReadAsync(keys, null, "main", cancellationToken).ConfigureAwait(false))
        {
            foreach (var value in result.Values)
            {
                if (value.Value is JsonValue v && v.TryGetValue<string>(out var text) && text.Length >= 12)
                {
                    secrets.Add((result.Key, value.Entity, text));
                }
            }
        }

        // 誰がどの秘密の持ち主か：持ち主（entity）の接続（アプリが付けた識別子）で送られた通信だけが許される
        var ownerSockets = await OwnerSocketsAsync(context, cancellationToken).ConfigureAwait(false);
        var appIds = context.Driver.Facts(0).AppIds();
        var sent = context.MessagesSinceBaseline().Where(m => m.Direction == MessageDirection.FromApp).ToList();
        var leaks = new JsonArray();
        foreach (var message in sent)
        {
            var text = Text(message);
            var sid = message.Connection.StartsWith("conn-", StringComparison.Ordinal) ? null : message.Connection;
            var recipient = sid != null && appIds.TryGetValue(sid, out var socketId) ? socketId : sid;
            var eventName = message.Channel is MessageChannel.Event or MessageChannel.Request ? message.Name : null;
            foreach (var (key, entity, value) in secrets)
            {
                if (!Contains(text, value))
                {
                    continue;
                }

                var owners = ownerSockets.TryGetValue(entity, out var list) ? list : [];
                var visibility = context.Config.Authority.Resolve(key).Visibility;
                var allowed = visibility == Visibility.Owner && recipient != null && owners.Contains(recipient);
                if (!allowed)
                {
                    var label = Label(message);
                    leaks.Add(new JsonObject { ["key"] = key, ["entity"] = entity, ["recipient"] = recipient, ["seq"] = message.Seq, ["origin"] = message.Origin.ToString(), ["event"] = label });
                    // 可視範囲を人間が書いていなければ（既定の「本人だけ」で検査した）、宣言待ち（第24.11節）
                    var declared = context.Config.Authority.Resolve(key).VisibilityDeclared;
                    findings.Add(Finding.Create(Name, "secret_to_other", Severity.Critical, 1, "hidden_info", $"本人にだけ送ってよい値 {key} が、別の利用者への通信（事実 {message.Seq}、{label}）に現れました{(declared ? string.Empty : "（可視範囲の宣言がないので、宣言待ち）")}", null, [], $"{key}:{eventName}") with { PendingDeclaration = declared ? null : "visibility " + key });
                }
            }
        }

        // 侵入のフラグ：アプリから利用者への送受信と、基盤の水準の HTTP の応答のヘッダー
        if (context.Foundation.SecretFlag() is { } flag)
        {
            foreach (var message in sent.Where(m => Contains(Text(m), flag)))
            {
                findings.Add(Finding.Create(Name, "flag_read", Severity.Critical, 1, "server_intrusion", $"サーバー上のフラグファイルの中身が、利用者側への通信（事実 {message.Seq}）に現れました（侵入）", null, [], "flag"));
            }

            foreach (var exchange in context.Foundation.HttpExchanges(context.Baseline.RecordsSeq, null).Where(h => Contains(h.ResponseHeaders ?? string.Empty, flag)))
            {
                findings.Add(Finding.Create(Name, "flag_read", Severity.Critical, 1, "server_intrusion", $"サーバー上のフラグファイルの中身が、利用者側への通信（生の記録 {exchange.Seq}）に現れました（侵入）", null, [], "flag"));
            }
        }

        if (leaks.Count > 0)
        {
            var path = context.Write("secret-leaks", leaks);
            findings = findings.Select(f => f with { Evidence = [Report.Evidence(context, "漏洩の一覧", path)] }).ToList();
        }

        return Report.Of(Name, findings, stopwatch);
    }

    /// <summary>送受信の、照合に使う文（名前と、正規化した中身）。</summary>
    private static string Text(MessageFact message) => (message.Name ?? string.Empty) + FactJson.Canonical(message.Payload);

    /// <summary>送受信の種類を表す名前（イベントならイベント名、返事なら ack、枠ならその名前）。</summary>
    private static string? Label(MessageFact message) => message.Channel == MessageChannel.Response ? "ack" : message.Name;

    /// <summary>持ち主（state の entity）から、その人の socket.id（再接続で変わるので、記録の中のすべて）への対応。</summary>
    private static async Task<Dictionary<string, HashSet<string>>> OwnerSocketsAsync(JudgeContext context, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var owner = context.Config.Authority.Ownership.Values.FirstOrDefault(o => o.Entity == "player");
        if (owner == null || !context.Config.State.Keys.TryGetValue(owner.OwnerKey, out var key))
        {
            return map;
        }

        var reader = new StateReader(context.Platform);
        foreach (var value in (await reader.ReadAsync([key], null, "main", cancellationToken).ConfigureAwait(false))[0].Values)
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { value.Entity };
            if (value.Value is JsonValue v && v.TryGetValue<string>(out var socket))
            {
                set.Add(socket);
            }

            map[value.Entity] = set;
        }

        return map;
    }

    /// <summary>そのまま、一部（先頭16文字）、base64、URL エンコード、16進のどれかで含まれるか（第3.2節）。</summary>
    public static bool Contains(string haystack, string secret)
    {
        ArgumentNullException.ThrowIfNull(haystack);
        ArgumentNullException.ThrowIfNull(secret);
        if (haystack.Contains(secret, StringComparison.Ordinal))
        {
            return true;
        }

        if (secret.Length >= 32 && haystack.Contains(secret[..16], StringComparison.Ordinal))
        {
            return true;
        }

        var bytes = Encoding.UTF8.GetBytes(secret);
        return haystack.Contains(Convert.ToBase64String(bytes).TrimEnd('='), StringComparison.Ordinal)
            || haystack.Contains(Uri.EscapeDataString(secret), StringComparison.Ordinal)
            || (secret.All(char.IsAsciiLetterOrDigit) && haystack.Contains(Convert.ToHexStringLower(bytes), StringComparison.Ordinal));
    }
}

/// <summary>
/// 送ってよい項目の一覧（authority.yaml の sent）にない項目が、サーバーから送られていないか（新しい項目は漏洩の入口になりうる）。
/// 候補（段階2）として報告する。
/// </summary>
public sealed class SentSchemaJudge : IJudge
{
    private readonly IReadOnlyList<SentMessage>? _messages;

    /// <summary>作る。messages を渡すと、それを調べる（適合テスト D の陽性の確認、過去の試行の判定し直し）。省くと、基準より後の事実。</summary>
    public SentSchemaJudge(IReadOnlyList<SentMessage>? messages = null)
    {
        _messages = messages;
    }

    /// <inheritdoc />
    public string Name => "sent_schema";

    /// <summary>事実のうち、アプリが送った名前の付いた知らせと要求（過去の試行のセッションを判定し直すとき）。</summary>
    public static IReadOnlyList<SentMessage> SentOf(IEnumerable<Fact> facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.Messages()
            .Where(m => m.Direction == MessageDirection.FromApp && m.Channel is MessageChannel.Event or MessageChannel.Request)
            .Select(m => new SentMessage(m.Name, m.Payload?.DeepClone()))
            .ToList();
    }

    /// <inheritdoc />
    public Task<JudgeReport> JudgeAsync(JudgeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var schemas = context.Config.Authority.Sent;
        if (schemas.Count == 0)
        {
            return Task.FromResult(Report.Skip(Name, "authority.yaml に sent の宣言がない"));
        }

        var stopwatch = Stopwatch.StartNew();
        var findings = new List<Finding>();
        var unknownEvents = new HashSet<string>(StringComparer.Ordinal);
        var unknownPaths = new HashSet<string>(StringComparer.Ordinal);
        var messages = _messages ?? context.MessagesSinceBaseline()
            .Where(m => m.Direction == MessageDirection.FromApp && m.Channel is MessageChannel.Event or MessageChannel.Request)
            .Select(m => new SentMessage(m.Name, m.Payload))
            .ToList();
        foreach (var message in messages)
        {
            var name = message.Name ?? string.Empty;
            if (!schemas.TryGetValue(name, out var schema))
            {
                unknownEvents.Add(name);
                continue;
            }

            if (message.Args is not JsonArray args || args.Count == 0 || args[0] is not JsonObject payload)
            {
                continue;
            }

            // 入れ子までたどる：宣言にちょうどある位置なら、その下はすべて許す。宣言がその下を細かく書いていれば、中に入って調べる
            void Walk(JsonNode? node, string path)
            {
                if (schema.Paths.Contains(path, StringComparer.Ordinal))
                {
                    return;
                }

                if (node is JsonObject obj && schema.Paths.Any(p => p.StartsWith(path + ".", StringComparison.Ordinal)))
                {
                    foreach (var child in obj)
                    {
                        Walk(child.Value, path + "." + child.Key);
                    }

                    return;
                }

                if (node is JsonArray array && schema.Paths.Any(p => p.StartsWith(path + "[*]", StringComparison.Ordinal)))
                {
                    foreach (var item in array)
                    {
                        Walk(item, path + "[*]");
                    }

                    return;
                }

                unknownPaths.Add($"{name} {path}");
            }

            foreach (var pair in payload)
            {
                Walk(pair.Value, "$." + pair.Key);
            }
        }

        foreach (var name in unknownEvents)
        {
            // そのイベントの送ってよい路を、人間が書いていない（宣言待ち。第24.11節）
            findings.Add(Finding.Create(Name, "unknown_event", Severity.Medium, 2, "hidden_info", $"送ってよい一覧にないイベントが送られています：{name}（送ってよい路の宣言がないので、宣言待ち）", null, [], "event:" + name) with { PendingDeclaration = "sent " + name });
        }

        foreach (var path in unknownPaths)
        {
            findings.Add(Finding.Create(Name, "unknown_path", Severity.High, 2, "hidden_info", $"送ってよい一覧にない項目が送られています：{path}", null, [], "path:" + path));
        }

        return Task.FromResult(Report.Of(Name, findings, stopwatch));
    }
}

/// <summary>アプリから利用者へ送られた知らせ（名前と、引数の配列）。送られた状態の路の許可リストの判定に渡す。</summary>
public sealed record SentMessage(string? Name, JsonNode? Args);

/// <summary>判定器をまとめて実行する。</summary>
public static class JudgeRunner
{
    /// <summary>段階1の判定器の一覧。</summary>
    public static IReadOnlyList<IJudge> Stage1() => [new AppHealthJudge(), new LogJudge(), new InvariantJudge(), new SecretLeakJudge(), new SentSchemaJudge()];

    /// <summary>すべて実行し、結果を run に書く。</summary>
    public static async Task<IReadOnlyList<JudgeReport>> RunAsync(JudgeContext context, IReadOnlyList<IJudge> judges, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(judges);
        var reports = new List<JudgeReport>();
        foreach (var judge in judges)
        {
            try
            {
                reports.Add(await judge.JudgeAsync(context, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception e) when (e is CustosException or TimeoutException or InvalidOperationException or IOException)
            {
                reports.Add(new JudgeReport(judge.Name, false, "判定器が失敗しました：" + e.Message, [], 0));
            }
        }

        return reports;
    }

    /// <summary>結果を表にする。</summary>
    public static string Summarize(IReadOnlyList<JudgeReport> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var builder = new StringBuilder();
        foreach (var report in reports)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"[{report.Judge}] {(report.Ran ? $"{report.Findings.Count} 件" : "未実行：" + report.SkippedReason)}");
            foreach (var (finding, count) in Findings.Group(report.Findings))
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"  - {finding.Severity} 段階{finding.Stage} {finding.Summary}{(count > 1 ? $"（×{count}）" : string.Empty)}");
            }
        }

        return builder.ToString();
    }
}
