using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Statistics;
using Custos.Web.SocketIO.Agents;
using Custos.Web.SocketIO.Judges;

namespace Custos.Web.SocketIO.Calibration;

/// <summary>検証役の判定（bug / no_bug / unknown）と理由。Seqs は根拠に挙げた記録の seq（AI の検証役が挙げたとき）。</summary>
public sealed record BlindVerdict(string Verdict, string Detail, IReadOnlyList<long>? Seqs = null);

/// <summary>
/// 結論を伏せた判定し直し（抜き取り検証の検証役。設計書 第21章）。証拠（通信の記録のセッションと範囲）だけを見て、誤りがあるかを判定する。
/// 代役（scripted）は、通信の記録に対する機械判定（送信の不変条件、送ってよい項目）で判定し直す。探索と同じ機械判定なので独立性は低く、
/// 探索が見落としたものに対する感度は低く出る（それを測るのが目的）。
/// Claude Code の検証役（agents.yaml の verifier のモデル）には、ゲームのルール（検証用リポジトリの rules/*.md）と、通信の記録を1行ずつにしたもの
/// （<see cref="EvidenceText"/>）だけを渡し、ツールなしで判定させる。探索役の結論と、判定器の結果は渡さない。
/// </summary>
public static class BlindVerifier
{
    /// <summary>
    /// 判定する。ignore に入っている所見（キー）は数えない（感度の測定で、パッチなしのビルドの証拠でも出る所見を除くため）。
    /// </summary>
    public static async Task<BlindVerdict> JudgeAsync(Lab.Lab lab, Run run, string agent, string recordsSession, long from, long? to, CancellationToken cancellationToken, IReadOnlySet<string>? ignore = null)
    {
        ArgumentNullException.ThrowIfNull(lab);
        if (agent == "claude-code")
        {
            return await JudgeWithClaudeAsync(lab, run, recordsSession, from, to, cancellationToken).ConfigureAwait(false);
        }

        if (await FindingsAsync(lab, run, recordsSession, from, to, cancellationToken).ConfigureAwait(false) is not { } findings)
        {
            return new BlindVerdict("unknown", "証拠の記録が見つからない：" + recordsSession);
        }

        return findings.FirstOrDefault(f => ignore == null || !ignore.Contains(f.Key)) is { Key: not null } hit
            ? new BlindVerdict("bug", hit.Summary)
            : new BlindVerdict("no_bug", ignore is { Count: > 0 } && findings.Count > 0 ? "パッチなしの証拠でも出る所見のほかに、問題は見つからなかった" : "証拠の記録を判定し直して、問題は見つからなかった");
    }

    /// <summary>Claude Code の検証役で判定する。</summary>
    private static async Task<BlindVerdict> JudgeWithClaudeAsync(Lab.Lab lab, Run run, string recordsSession, long from, long? to, CancellationToken cancellationToken)
    {
        var launcher = new ClaudeCodeLauncher(lab);
        if (launcher.Unavailable() is { } reason)
        {
            return new BlindVerdict("unknown", "検証役（Claude Code）を起動できない：" + reason);
        }

        var events = Path.Combine(lab.Workspace.RecordsDir, recordsSession, "events.jsonl");
        if (!File.Exists(events))
        {
            return new BlindVerdict("unknown", "証拠の記録が見つからない：" + recordsSession);
        }

        if (RulesText(lab) is not { } spec)
        {
            return new BlindVerdict("unknown", "検証用リポジトリに rules/*.md（ゲームのルール）がない");
        }

        var evidence = EvidenceText.Build(File.ReadLines(events), from, to, EvidenceText.DefaultMaxChars);
        var prompt = $"# ゲームのルール\n\n{spec}\n\n# 通信の記録\n\n{evidence}\n\nこの記録に不具合があるかを判定し、指定の JSON の形で返してください。";
        var model = lab.Config.Agents?.Roles.GetValueOrDefault("verifier")?.Model;
        var transcript = Path.Combine(run.Dir, "verifier", string.Create(CultureInfo.InvariantCulture, $"{recordsSession}-{from}-{to}.txt"));
        var result = await launcher.RunAsync("verifier", model, RolePrompts.Verifier, [], RolePrompts.VerdictSchema, prompt, transcript, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return new BlindVerdict("unknown", "検証役が動かなかった：" + result.Error);
        }

        var verdict = result.Structured?["verdict"]?.ToString();
        var why = result.Structured?["reason"]?.ToString() ?? result.ResultText ?? string.Empty;
        return verdict is "bug" or "no_bug" or "unknown" ? new BlindVerdict(verdict, why, Seqs(result.Structured?["seqs"])) : new BlindVerdict("unknown", "検証役の答えが決めた形でない：" + why);
    }

    /// <summary>検証役が根拠に挙げた seq（整数でないものは捨てる）。</summary>
    public static IReadOnlyList<long> Seqs(JsonNode? node) =>
        (node as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<long>(out var n) ? n : (long?)null).OfType<long>().Distinct().ToList();

    /// <summary>検証役と仲裁役に渡すゲームのルール（検証用リポジトリの rules/*.md を名前の順につないだもの）。なければ null。</summary>
    public static string? RulesText(Lab.Lab lab)
    {
        ArgumentNullException.ThrowIfNull(lab);
        var rules = Path.Combine(lab.Workspace.VerifyRepo, "rules");
        var spec = Directory.Exists(rules) ? string.Join("\n\n", Directory.GetFiles(rules, "*.md").Order(StringComparer.Ordinal).Select(File.ReadAllText)) : string.Empty;
        return spec.Trim().Length == 0 ? null : spec;
    }

    /// <summary>代役の検証役が証拠から見つける所見（キーと説明）。記録がなければ null。</summary>
    public static async Task<IReadOnlyList<(string Key, string Summary)>?> FindingsAsync(Lab.Lab lab, Run run, string recordsSession, long from, long? to, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lab);
        var sessionDir = Path.Combine(lab.Workspace.RecordsDir, recordsSession);
        if (!Directory.Exists(sessionDir))
        {
            return null;
        }

        var found = new List<(string Key, string Summary)>();
        var store = new Records.RecordStore(sessionDir);
        using (var db = await RecordsDatabase.BuildAsync(lab, store, from, to, false, cancellationToken).ConfigureAwait(false))
        {
            foreach (var invariant in (lab.Config.Invariants?.Invariants ?? []).Where(i => i.Kind == InvariantKind.SentSql && i.Query != null))
            {
                try
                {
                    if (db.Query(invariant.Query ?? string.Empty).Rows.Count > 0)
                    {
                        found.Add(("invariant:" + invariant.Id, $"証拠の記録で不変条件 {invariant.Id} が破れている"));
                    }
                }
                catch (Microsoft.Data.Sqlite.SqliteException)
                {
                }
            }
        }

        // 送ってよい項目（記録のセッションの中だけを見る）
        var baseline = await JudgeContext.CaptureAsync(lab, cancellationToken).ConfigureAwait(false);
        var schema = await new SentSchemaJudge(store).JudgeAsync(new JudgeContext(lab, run, baseline), cancellationToken).ConfigureAwait(false);
        found.AddRange(schema.Findings.Where(f => f.Category != "coverage").Select(f => ("schema:" + f.Fingerprint, f.Summary)));
        return found;
    }
}

/// <summary>
/// 検証役（AI）に渡す証拠：通信の記録（events.jsonl）のうち、Socket.IO のイベントと確認応答を1行ずつにしたもの。
/// 接続ごとに「接続1」「接続2」…と名前を付け、引数は長ければ切り詰める。全体が maxChars を超えたら、そこで打ち切って残りの件数を書く
/// （探索ではボットの対局が先に記録されるので、対局の部分が入る）。
/// </summary>
public static class EvidenceText
{
    /// <summary>既定の上限（文字数）。</summary>
    public const int DefaultMaxChars = 150_000;

    /// <summary>引数の上限（文字数）。</summary>
    public const int MaxArgsChars = 600;

    /// <summary>作る。from より後、to 以下の seq の記録を使う。</summary>
    public static string Build(IEnumerable<string> lines, long from, long? to, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var text = new System.Text.StringBuilder();
        var skipped = 0;
        foreach (var row in Rows(lines, from, to))
        {
            var line = row.Format(MaxArgsChars);
            if (text.Length + line.Length + 1 > maxChars)
            {
                skipped++;
                continue;
            }

            text.AppendLine(line);
        }

        if (skipped > 0)
        {
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"…（以降 {skipped} 件は、記録が長いため省略）"));
        }

        return text.Length == 0 ? "（この範囲に Socket.IO のイベントの記録はない）" : text.ToString();
    }

    /// <summary>
    /// 根拠に挙げた seq の記録と、その前後 context 件を、引数を maxArgsChars まで残して並べる（仲裁役に渡す。<see cref="Build"/> は引数を切り詰めるので、
    /// 検証役の読み違いを確かめられないことがある）。接続の名前は <see cref="Build"/> と同じ。範囲にない seq はその旨を書く。
    /// </summary>
    public static string Cited(IEnumerable<string> lines, long from, long? to, IReadOnlyCollection<long> seqs, int context, int maxArgsChars)
    {
        ArgumentNullException.ThrowIfNull(seqs);
        if (seqs.Count == 0)
        {
            return "（検証役は根拠の seq を挙げていない）";
        }

        var rows = Rows(lines, from, to).ToList();
        var wanted = new HashSet<long>(seqs);
        var keep = new SortedSet<int>();
        for (var i = 0; i < rows.Count; i++)
        {
            if (wanted.Contains(rows[i].Seq))
            {
                for (var j = Math.Max(0, i - context); j <= Math.Min(rows.Count - 1, i + context); j++)
                {
                    keep.Add(j);
                }
            }
        }

        var text = new System.Text.StringBuilder();
        var previous = -2;
        foreach (var i in keep)
        {
            if (previous >= 0 && i != previous + 1)
            {
                text.AppendLine("…");
            }

            text.AppendLine((wanted.Contains(rows[i].Seq) ? "▶ " : "  ") + rows[i].Format(maxArgsChars));
            previous = i;
        }

        var missing = seqs.Where(q => !rows.Any(r => r.Seq == q)).Order().ToList();
        if (missing.Count > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"（根拠の seq のうち {string.Join(", ", missing)} は、この範囲の Socket.IO のイベントの記録にない）");
        }

        return text.ToString();
    }

    /// <summary>記録の1行（Socket.IO のイベントと確認応答）。</summary>
    private sealed record Row(long Seq, string Time, int Connection, string Direction, string Name, string Args)
    {
        public string Format(int maxArgsChars)
        {
            var args = Args.Length > maxArgsChars ? Args[..maxArgsChars] + "…（切り詰め）" : Args;
            return string.Create(CultureInfo.InvariantCulture, $"{Seq} {Time} 接続{Connection} {Direction} {Name} {args}");
        }
    }

    /// <summary>from より後、to 以下の seq の、Socket.IO のイベントと確認応答。接続には、初めて出た順に番号を付ける。</summary>
    private static IEnumerable<Row> Rows(IEnumerable<string> lines, long from, long? to)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }

            JsonObject? e;
            try
            {
                e = JsonNode.Parse(line) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                continue;
            }

            var seq = e?["seq"]?.GetValue<long>() ?? 0;
            if (e == null || seq <= from || (to is { } last && seq > last) || e["kind"]?.ToString() != "eio" || e["sio"]?.ToString() is not ("event" or "ack"))
            {
                continue;
            }

            var sid = e["sid"]?.ToString() ?? "-";
            if (!names.TryGetValue(sid, out var number))
            {
                number = names.Count + 1;
                names[sid] = number;
            }

            var direction = e["dir"]?.ToString() == "c2s" ? "→サーバー" : "←サーバー";
            var name = e["sio"]?.ToString() == "ack" ? "（確認応答）" : e["event_name"]?.ToString() ?? "?";
            var time = DateTimeOffset.TryParse(e["ts"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts) ? ts.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) : "-";
            yield return new Row(seq, time, number, direction, name, e["args"]?.ToJsonString() ?? string.Empty);
        }
    }
}

/// <summary>1回の測定の結果。</summary>
/// <param name="AllFlagged">すべての校正用バグの証拠のうち、指摘した件数（理由を確かめたときは、理由が校正用バグと合うものだけ）。</param>
/// <param name="MissedFlagged">探索が見落とした校正用バグの証拠のうち、指摘した件数（同上）。</param>
/// <param name="ReasonChecked">指摘の理由を仲裁役で確かめたか（AI の検証役。第21.2節）。</param>
/// <param name="AllFlaggedRaw">理由を確かめる前の、「誤り」と言った件数（すべて）。</param>
/// <param name="MissedFlaggedRaw">理由を確かめる前の、「誤り」と言った件数（見落としたもの）。</param>
/// <param name="BaseRuling">パッチなしの証拠で「誤り」と言ったときの、仲裁役の判断（confirmed なら、アプリの本物の不具合の疑い）。</param>
public sealed record VerifierMeasurement(
    string Calibration,
    DateTimeOffset At,
    string Agent,
    int AllTotal,
    int AllFlagged,
    int MissedTotal,
    int MissedFlagged,
    IReadOnlyList<JsonObject> Rows,
    string? BaseVerdict = null,
    bool ReasonChecked = false,
    int AllFlaggedRaw = 0,
    int MissedFlaggedRaw = 0,
    string? BaseRuling = null);

/// <summary>測定の集計（<see cref="VerifierSensitivity.Tally"/>）。</summary>
public sealed record VerifierTally(int AllTotal, int AllFlagged, int MissedTotal, int MissedFlagged, int AllFlaggedRaw, int MissedFlaggedRaw);

/// <summary>
/// 検証役の感度の測定（設計書 第21.2節）。校正で探索が見落とした校正用バグの証拠を、結論を伏せて検証役に見せ、何割を「誤り」と指摘できたかを測る。
/// すべての校正用バグの証拠で測った感度もあわせて出し、低い方（95%信頼区間の下限）を使う。測定値は校正のたびに累積する（data/calibration/verifier.jsonl）。
/// AI の検証役の「誤り」の指摘は、仲裁役（<see cref="Arbiter.MatchSeedAsync"/>）が、校正用バグの誤りを指していて記録で裏付けられるかを確かめ、合うものだけを数える。
/// 2026-11-29、Haiku の測定で、指摘の多くが校正用バグと関係のない通信の読み違い（choices が1つの通知、山札切れの比べ合い、deadline のミリ秒）で、
/// 理由を見ずに数えた感度（91 %）は見かけだけ高かった。理由を確かめていない AI の検証役の測定は、累積に数えない。
/// </summary>
public static class VerifierSensitivity
{
    /// <summary>感度の基準（第21.3節。これを下回る種類は、AI での検証をやめて人間の担当にする）。</summary>
    public const double Threshold = 0.7;

    private static string HistoryPath(Workspace workspace) => Path.Combine(workspace.DataDir, "calibration", "verifier.jsonl");

    /// <summary>代役（機械判定）の検証役か。代役の指摘は所見のキーで、パッチなしの証拠でも出るキーを除いて数える（理由の照合はしない）。</summary>
    public static bool IsScripted(string agent) => agent == "scripted";

    /// <summary>校正の結果（runs/&lt;ID&gt;-calibrate/calibration/&lt;seed&gt;.json の evidence）から測る。</summary>
    public static async Task<VerifierMeasurement> MeasureAsync(Lab.Lab lab, Run run, string calibrationDir, string agent, Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lab);
        ArgumentNullException.ThrowIfNull(log);
        // 基準（パッチなし）の証拠でも出る所見は、校正用バグの指摘に数えない（検証役が何にでも「誤り」と言うと、感度が見かけだけ高くなる）
        var basePath = Path.Combine(calibrationDir, "calibration", "base.json");
        if (!File.Exists(basePath) || (JsonNode.Parse(await File.ReadAllTextAsync(basePath, cancellationToken).ConfigureAwait(false)) as JsonObject)?["evidence"] is not JsonObject baseEvidence
            || baseEvidence["session"]?.ToString() is not { } baseSession)
        {
            throw new CustosException("この校正には基準（パッチなし）の証拠の場所がありません（この版より前の校正）。calibrate をやり直してください");
        }

        var baseFrom = baseEvidence["from"]?.GetValue<long>() ?? 0;
        var baseTo = baseEvidence["to"]?.GetValue<long?>();
        var ignore = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<JsonObject>();
        string? baseVerdict = null;
        string? baseRuling = null;
        var checkReasons = !IsScripted(agent);
        if (checkReasons)
        {
            // AI の検証役は、パッチなしの証拠も同じように判定させる。「誤り」と言ったら、仲裁役に本物か確かめさせる（本物なら、アプリの不具合の疑い）。
            // 校正用バグの証拠での指摘は理由を確かめて数えるので、パッチなしの誤検出で測定ごと外すことはしない（何にでも「誤り」と言う検証役でも、
            // 理由が校正用バグと合わなければ数えない）
            var verdict = await BlindVerifier.JudgeAsync(lab, run, agent, baseSession, baseFrom, baseTo, cancellationToken).ConfigureAwait(false);
            baseVerdict = verdict.Verdict;
            var row = Row("base", null, verdict);
            log($"基準（パッチなし）：検証役 {verdict.Verdict}（{verdict.Detail}）");
            if (verdict.Verdict == "bug")
            {
                var ruling = await Arbiter.ResolveAsync(lab, run, "base", verdict, baseSession, baseFrom, baseTo, cancellationToken).ConfigureAwait(false);
                baseRuling = ruling.Decision;
                row["ruling"] = ruling.ToJson();
                log($"  仲裁役：{ruling.Decision}（{ruling.Reason}）{(ruling.Decision == "confirmed" ? "。パッチなしのビルドの本物の不具合の疑い：確かめて登録簿に登録する（custos bug add）" : string.Empty)}");
            }

            rows.Add(row);
        }
        else
        {
            ignore = (await BlindVerifier.FindingsAsync(lab, run, baseSession, baseFrom, baseTo, cancellationToken).ConfigureAwait(false) ?? [])
                .Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            log($"基準（パッチなし）の証拠で出る所見：{ignore.Count} 種類（校正用バグの指摘に数えない）");
        }

        var seeds = checkReasons ? SeedStore.Load(lab.Workspace).ToDictionary(d => d.Id, StringComparer.Ordinal) : new Dictionary<string, SeedDefinition>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(Path.Combine(calibrationDir, "calibration"), "seed-*.json").Order(StringComparer.Ordinal))
        {
            var node = JsonNode.Parse(await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false)) as JsonObject ?? [];
            var seed = node["seed"]?.ToString() ?? Path.GetFileNameWithoutExtension(file);
            if (node["evidence"] is not JsonObject evidence || evidence["session"]?.ToString() is not { } session)
            {
                rows.Add(new JsonObject { ["seed"] = seed, ["verdict"] = "unknown", ["detail"] = "証拠の記録の場所がない（この版より前の校正）" });
                continue;
            }

            var detected = node["detected"]?.GetValue<bool>() == true;
            var from = evidence["from"]?.GetValue<long>() ?? 0;
            var to = evidence["to"]?.GetValue<long?>();
            var verdict = await BlindVerifier.JudgeAsync(lab, run, agent, session, from, to, cancellationToken, ignore).ConfigureAwait(false);
            var row = Row(seed, detected, verdict);
            log($"{seed}（探索で{(detected ? "見つかった" : "見落とした")}）：検証役 {verdict.Verdict}（{verdict.Detail}）");
            if (checkReasons && verdict.Verdict == "bug")
            {
                var ruling = seeds.TryGetValue(seed, out var definition)
                    ? await Arbiter.MatchSeedAsync(lab, run, definition, verdict, session, from, to, cancellationToken).ConfigureAwait(false)
                    : new ArbiterRuling("error", "校正用バグの定義（seeds/" + seed + "/meta.yaml）がない", "-");
                row["reason_match"] = ruling.ToJson();
                log($"  仲裁役：{ruling.Decision}（{ruling.Reason}）");
            }

            rows.Add(row);
        }

        var tally = Tally(rows, checkReasons);
        // 仲裁役が判断できなかった指摘（動かなかった、答えが決めた形でない）は、指摘に数えていない。件数を残す（多ければ測り直す）
        var unjudged = rows.Count(r => r["reason_match"]?["decision"]?.ToString() == "error");
        var measurement = new VerifierMeasurement(run.Id, DateTimeOffset.UtcNow, agent, tally.AllTotal, tally.AllFlagged, tally.MissedTotal, tally.MissedFlagged, rows, baseVerdict, checkReasons, tally.AllFlaggedRaw, tally.MissedFlaggedRaw, baseRuling);
        if (tally.AllTotal > 0)
        {
            var path = HistoryPath(lab.Workspace);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? lab.Workspace.DataDir);
            var line = new JsonObject
            {
                ["calibration"] = Path.GetFileName(calibrationDir), ["run"] = run.Id, ["at"] = measurement.At, ["agent"] = agent,
                ["all_total"] = tally.AllTotal, ["all_flagged"] = tally.AllFlagged, ["missed_total"] = tally.MissedTotal, ["missed_flagged"] = tally.MissedFlagged,
            };
            if (checkReasons)
            {
                line["reason_checked"] = true;
                line["all_flagged_raw"] = tally.AllFlaggedRaw;
                line["missed_flagged_raw"] = tally.MissedFlaggedRaw;
            }

            if (baseVerdict != null)
            {
                line["base_verdict"] = baseVerdict;
            }

            if (baseRuling != null)
            {
                line["base_ruling"] = baseRuling;
            }

            if (unjudged > 0)
            {
                line["reason_unchecked"] = unjudged;
                log($"注意：仲裁役が判断できなかった指摘が {unjudged} 件あり、指摘に数えていない（感度は低めに出る。仲裁役を動かせる状態で測り直す）");
            }

            await File.AppendAllTextAsync(path, line.ToJsonString() + "\n", cancellationToken).ConfigureAwait(false);
        }

        return measurement;
    }

    private static JsonObject Row(string seed, bool? detected, BlindVerdict verdict)
    {
        var row = new JsonObject { ["seed"] = seed };
        if (detected is { } d)
        {
            row["explore_detected"] = d;
        }

        row["verdict"] = verdict.Verdict;
        row["detail"] = verdict.Detail;
        if (verdict.Seqs is { Count: > 0 } seqs)
        {
            row["seqs"] = new JsonArray(seqs.Select(q => (JsonNode?)q).ToArray());
        }

        return row;
    }

    /// <summary>
    /// 測定の行（seed、explore_detected、verdict、reason_match）を集計する。パッチなし（seed が base）と、判定できなかったもの（unknown）は数えない。
    /// checkReasons のときは、「誤り」と言ったもののうち、仲裁役が理由を校正用バグと合う（match）としたものだけを指摘に数える
    /// （no_match・unclear・仲裁役が動かなかったものは数えない。感度を高く見積もらない側に倒す）。
    /// </summary>
    public static VerifierTally Tally(IEnumerable<JsonObject> rows, bool checkReasons)
    {
        ArgumentNullException.ThrowIfNull(rows);
        int allTotal = 0, allFlagged = 0, missedTotal = 0, missedFlagged = 0, allRaw = 0, missedRaw = 0;
        foreach (var row in rows.Where(r => r["seed"]?.ToString() != "base"))
        {
            var verdict = row["verdict"]?.ToString();
            if (verdict is not ("bug" or "no_bug"))
            {
                continue;
            }

            var missed = row["explore_detected"]?.GetValue<bool>() != true;
            var raw = verdict == "bug";
            var counted = raw && (!checkReasons || row["reason_match"]?["decision"]?.ToString() == "match");
            allTotal++;
            allRaw += raw ? 1 : 0;
            allFlagged += counted ? 1 : 0;
            if (missed)
            {
                missedTotal++;
                missedRaw += raw ? 1 : 0;
                missedFlagged += counted ? 1 : 0;
            }
        }

        return new VerifierTally(allTotal, allFlagged, missedTotal, missedFlagged, allRaw, missedRaw);
    }

    /// <summary>
    /// 累積した感度（その検証役の、すべての測定の合計）。見落としたものと、すべてのものの、それぞれの 95% 信頼区間の下限のうち低い方を使う。
    /// 見落としたものが1件もなければ、すべてのもので出す。測定がなければ null。
    /// 数えない測定：excluded（後から測り方の誤りが分かったもの。note に理由）と、指摘の理由を確かめていない AI の検証役の測定（reason_checked がない）。
    /// </summary>
    public static (double Used, double? Missed, double? All, int MissedTotal, int AllTotal)? Cumulative(Workspace workspace, string agent)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var path = HistoryPath(workspace);
        if (!File.Exists(path))
        {
            return null;
        }

        int allTotal = 0, allFlagged = 0, missedTotal = 0, missedFlagged = 0;
        foreach (var node in File.ReadAllLines(path).Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)).OfType<JsonNode>()
            .Where(n => n["agent"]?.ToString() == agent && n["excluded"]?.GetValue<bool>() != true && (IsScripted(agent) || n["reason_checked"]?.GetValue<bool>() == true)))
        {
            allTotal += node["all_total"]?.GetValue<int>() ?? 0;
            allFlagged += node["all_flagged"]?.GetValue<int>() ?? 0;
            missedTotal += node["missed_total"]?.GetValue<int>() ?? 0;
            missedFlagged += node["missed_flagged"]?.GetValue<int>() ?? 0;
        }

        if (allTotal == 0)
        {
            return null;
        }

        double? all = Proportions.ClopperPearson(allFlagged, allTotal, 0.95).Lower;
        double? missed = missedTotal == 0 ? null : Proportions.ClopperPearson(missedFlagged, missedTotal, 0.95).Lower;
        var used = missed is { } m ? Math.Min(m, all.Value) : all.Value;
        return (used, missed, all, missedTotal, allTotal);
    }

    /// <summary>表示用の文字列。</summary>
    public static string Describe(VerifierMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        static string Rate(int hit, int total) => total == 0 ? "-" : string.Create(CultureInfo.InvariantCulture, $"{hit}/{total}（{(double)hit / total:P0}）");
        var baseNote = m.BaseVerdict switch
        {
            null => string.Empty,
            "bug" => $"。パッチなしの証拠も「誤り」と判定した（仲裁役：{m.BaseRuling ?? "-"}）",
            _ => $"。パッチなしの証拠は {m.BaseVerdict}",
        };
        var raw = m.ReasonChecked
            ? string.Create(CultureInfo.InvariantCulture, $"（理由が校正用バグと合うものだけを数えた。理由を確かめる前は、見落としたもので {m.MissedFlaggedRaw}、すべてで {m.AllFlaggedRaw}）")
            : string.Empty;
        return $"検証役（{m.Agent}）：探索が見落とした校正用バグの証拠で {Rate(m.MissedFlagged, m.MissedTotal)}、すべての校正用バグの証拠で {Rate(m.AllFlagged, m.AllTotal)} を「誤り」と指摘した{raw}{baseNote}";
    }
}
