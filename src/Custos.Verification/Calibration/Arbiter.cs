using System.Globalization;
using Custos.Core.Agents;
using Custos.Core.Calibration;
using Custos.Core.Results;
using Custos.Verification.Agents;
using Custos.Core.Foundations;

namespace Custos.Verification.Calibration;

/// <summary>
/// 仲裁役（agents.yaml の arbiter。設計書 第18.9節「食い違いの判断」）。検証役（AI）が「誤り」と言ったものを、通信の記録とルールに照らして確かめる。
/// 検証役の指摘は、記録の値の読み違い（時刻の計算、別の接続の値）や通信の読み方の誤りを含む（2026-11-29：Haiku の測定と抜き取りで、
/// 指摘の多くがそれだった）。そのまま数えると、感度は見かけだけ高くなり（第21.2節）、抜き取りの誤りは多く数えられる（第21.5節）。
/// 仲裁役には、検証役が見たのと同じ証拠に加えて、根拠に挙げた seq の記録を切り詰めずに渡し、ツールなしで判定させる。
/// - <see cref="MatchSeedAsync"/>：感度の測定。指摘が、仕込んだ校正用バグの誤りを指していて、記録で裏付けられるか（match / no_match / unclear）。
///   仲裁役には校正用バグの説明とパッチを見せる（仲裁役は検証役ではないので、独立性の測定を損なわない）。
/// - <see cref="ResolveAsync"/>：抜き取りの食い違い。指摘が記録で裏付けられ、ルールに反するか（confirmed / refuted / undecided）。
///   決められないもの（undecided）は人間が判断する（custos sample resolve）。
/// </summary>
public static class Arbiter
{
    /// <summary>根拠の seq の記録の、引数の上限（文字数）。</summary>
    public const int CitedArgsChars = 8_000;

    /// <summary>根拠の seq の前後に添える記録の件数。</summary>
    public const int CitedContext = 3;

    /// <summary>パッチの上限（文字数）。</summary>
    public const int PatchChars = 6_000;

    /// <summary>感度の測定での判断（指摘が校正用バグを指しているか）の JSON スキーマ。</summary>
    public const string MatchSchema = """
        {"type":"object","required":["decision","reason"],"properties":{
          "decision":{"type":"string","enum":["match","no_match","unclear"]},
          "reason":{"type":"string"}}}
        """;

    /// <summary>抜き取りの食い違いの判断の JSON スキーマ。</summary>
    public const string ResolveSchema = """
        {"type":"object","required":["decision","reason"],"properties":{
          "decision":{"type":"string","enum":["confirmed","refuted","undecided"]},
          "reason":{"type":"string"}}}
        """;

    /// <summary>感度の測定での仲裁役の指示。</summary>
    public const string MatchPrompt = """
        あなたは仲裁役です。検証役（別の AI）が、通信の記録を見て「アプリに不具合がある」と指摘しました。この記録は、わざと仕込んだ不具合（校正用バグ）を入れたビルドで取ったものです。
        検証役の指摘が、その校正用バグが起こした誤りを正しく指しているかを判定してください。検証役がどれだけ見つけられるか（感度）を測るための判定です。
        - match：指摘の内容が記録で裏付けられ（挙げた seq と値が、記録と合う）、かつ、校正用バグが起こす誤りそのもの、またはその直接の結果を指している。
        - no_match：指摘が記録と合わない（値の読み違い、時刻の計算違い、別の接続の値、存在しない記録）、ルールどおりの動きを誤りとしている、または校正用バグとは関係のない別のことを指している。
        - unclear：判断に要る記録が省略されていて確かめられない、など、どちらとも言えないとき。
        - 記録の時刻（deadline など）はミリ秒の UNIX 時刻のことがあります。計算は記録の値で確かめてください。
        - reason には、確かめた seq と値、校正用バグのどの誤りに当たるか（当たらないか）を具体的に書いてください。
        """;

    /// <summary>抜き取りの食い違いの仲裁役の指示。</summary>
    public const string ResolvePrompt = """
        あなたは仲裁役です。抜き取り検証で、探索役は「不具合なし」と報告し、検証役（別の AI）は同じ通信の記録を見て「不具合がある」と指摘しました。
        食い違いを、通信の記録とゲームのルールで確かめて判定してください。
        - confirmed：指摘の内容が記録で裏付けられ（挙げた seq と値が、記録と合う）、ルール（ルールの文面と、人間の決定）に反している。
        - refuted：指摘が記録と合わない（値の読み違い、時刻の計算違い、別の接続の値、存在しない記録）、または記録の動きはルールどおり（通信の読み方を誤っている）。
        - undecided：ルールの文面や人間の決定で決まらない、判断に要る記録が省略されていて確かめられない、など、人間の判断が要るとき。迷ったら undecided にしてください（人間が判断します）。
        - 記録の時刻（deadline など）はミリ秒の UNIX 時刻のことがあります。計算は記録の値で確かめてください。
        - reason には、確かめた seq と値、ルールのどの文に照らしたかを具体的に書いてください。
        """;

    /// <summary>感度の測定：検証役の「誤り」の指摘が、校正用バグの誤りを指しているか。</summary>
    public static Task<ArbiterRuling> MatchSeedAsync(IPlatform platform, Run run, SeedDefinition seed, BlindVerdict claim, string recordsSession, long from, long? to, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seed);
        var patch = File.Exists(seed.PatchPath) ? File.ReadAllText(seed.PatchPath) : string.Empty;
        if (patch.Length > PatchChars)
        {
            patch = patch[..PatchChars] + "\n…（切り詰め）";
        }

        var subject = $"# 仕込んだ校正用バグ\n\n- ID：{seed.Id}\n- 種類：{seed.Kind}\n- 説明：{seed.Description}\n\nパッチ（参考）：\n```diff\n{patch}\n```";
        return RunAsync(platform, run, "match-" + seed.Id, MatchPrompt, MatchSchema, ["match", "no_match", "unclear"], subject, claim, recordsSession, from, to, cancellationToken);
    }

    /// <summary>抜き取りの食い違い：検証役の「誤り」の指摘が、記録で裏付けられ、ルールに反するか。</summary>
    public static Task<ArbiterRuling> ResolveAsync(IPlatform platform, Run run, string target, BlindVerdict claim, string recordsSession, long from, long? to, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return RunAsync(platform, run, "resolve-" + target.Replace('/', '_').Replace(':', '_'), ResolvePrompt, ResolveSchema, ["confirmed", "refuted", "undecided"], $"# 確認対象\n\n{target}", claim, recordsSession, from, to, cancellationToken);
    }

    private static async Task<ArbiterRuling> RunAsync(IPlatform platform, Run run, string name, string systemPrompt, string schema, IReadOnlyList<string> decisions, string subject, BlindVerdict claim, string recordsSession, long from, long? to, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(claim);
        // 仲裁役のエージェントとモデルは agents.yaml の arbiter（書いてなければ defaults、agents.yaml がなければ claude-code）
        var arbiter = AgentSelection.Configured(platform.Config.Agents, "arbiter");
        var by = arbiter.Agent == AgentNames.ClaudeCode ? "arbiter:" + (arbiter.Model ?? "default") : "arbiter:" + arbiter.Label;
        var launcher = AgentLaunchers.Create(platform, arbiter.Agent);
        if (launcher.Unavailable() is { } reason)
        {
            return new ArbiterRuling("error", $"仲裁役（{arbiter.Agent}）を起動できない：" + reason, by);
        }

        if (BlindVerifier.SessionFacts(platform, recordsSession) is not { } facts)
        {
            return new ArbiterRuling("error", "証拠の記録が見つからない：" + recordsSession, by);
        }

        if (BlindVerifier.RulesText(platform) is not { } spec)
        {
            return new ArbiterRuling("error", "検証用リポジトリに rules/*.md（ゲームのルール）がない", by);
        }

        var prompt = Prompt(spec, subject, claim, EvidenceText.Cited(facts, from, to, claim.Seqs ?? [], CitedContext, CitedArgsChars), EvidenceText.Build(facts, from, to, EvidenceText.DefaultMaxChars));
        var transcript = Path.Combine(run.Dir, "arbiter", string.Create(CultureInfo.InvariantCulture, $"{name}-{recordsSession}-{from}-{to}.txt"));
        var result = await launcher.RunAsync(new AgentRunRequest("arbiter", arbiter.Model, systemPrompt, AgentTools.None, schema, prompt, transcript), cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return new ArbiterRuling("error", "仲裁役が動かなかった：" + result.Error, by);
        }

        var decision = result.Structured?["decision"]?.ToString();
        var why = result.Structured?["reason"]?.ToString() ?? result.ResultText ?? string.Empty;
        return decision != null && decisions.Contains(decision) ? new ArbiterRuling(decision, why, by) : new ArbiterRuling("error", "仲裁役の答えが決めた形でない：" + why, by);
    }

    /// <summary>仲裁役に渡す文（記録は検証役が見たものと、根拠の seq の切り詰めない記録）。</summary>
    public static string Prompt(string rules, string subject, BlindVerdict claim, string cited, string evidence)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var seqs = claim.Seqs is { Count: > 0 } s ? string.Join(", ", s) : "（挙げていない）";
        return $"# ゲームのルール\n\n{rules}\n\n{subject}\n\n# 検証役の指摘\n\n- 判定：{claim.Verdict}\n- 根拠の seq：{seqs}\n- 理由：\n{claim.Detail}\n\n"
            + $"# 根拠の seq の記録（前後 {CitedContext} 件を含む。引数を切り詰めない）\n\n{cited}\n\n# 通信の記録（検証役が見たもの）\n\n{evidence}\n\n指定の JSON の形で返してください。";
    }
}

