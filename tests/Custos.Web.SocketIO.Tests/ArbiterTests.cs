using System.Text.Json.Nodes;
using Custos.Core.Calibration;
using Custos.Core.Util;
using Custos.Statistics.Sampling;
using Custos.Core.Facts;
using Custos.Verification.Calibration;

namespace Custos.Web.SocketIO.Tests;

/// <summary>
/// 検証役の指摘の確かめ（設計書 第21.2節の理由の照合、第21.5節の4の食い違いの解消）。
/// 仲裁役に渡す根拠の記録、感度の数え方（理由が校正用バグと合うものだけ）、抜き取りの集計（判断待ちは誤りに数える）。
/// </summary>
public sealed class ArbiterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "custos-arbiter-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _workspace;

    public ArbiterTests()
    {
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "verify"), Path.Combine(_root, "data"), Path.Combine(_root, "app"), Path.Combine(_root, "framework"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MessageFact Event(long seq, string sid, string dir, string name, string args) =>
        TestFacts.Message(seq, $"2026-11-29T12:00:00.{seq:D3}+00:00", sid, dir == "c2s" ? MessageDirection.ToApp : MessageDirection.FromApp, MessageChannel.Event, name, args);

    [Fact]
    public void CitedRecordsKeepFullArgumentsAroundTheCitedSeqsWithTheSameConnectionNames()
    {
        var big = new string('x', 2_000);
        var lines = new List<Fact>();
        for (var i = 1; i <= 20; i++)
        {
            lines.Add(Event(i, i % 2 == 0 ? "B" : "A", "s2c", "gameStateUpdate", $$"""[{"n":{{i}},"pad":"{{big}}"}]"""));
        }

        var cited = EvidenceText.Cited(lines, 0, null, [10, 99], 1, 8_000);
        // 根拠の seq に印、前後1件、切り詰めない引数
        Assert.Contains("▶ 10 12:00:00.010 接続2 ←サーバー gameStateUpdate", cited, StringComparison.Ordinal);
        Assert.Contains("  9 12:00:00.009 接続1", cited, StringComparison.Ordinal);
        Assert.Contains("  11 12:00:00.011 接続1", cited, StringComparison.Ordinal);
        Assert.DoesNotContain(" 8 12:00:00.008", cited, StringComparison.Ordinal);
        Assert.DoesNotContain("切り詰め", cited, StringComparison.Ordinal);
        Assert.Contains(big, cited, StringComparison.Ordinal);
        // 範囲にない seq はその旨を書く（検証役が存在しない記録を挙げた）
        Assert.Contains("99 は、この範囲のイベントの記録にない", cited, StringComparison.Ordinal);
        // 証拠（Build）と同じ接続の名前
        Assert.Contains("10 12:00:00.010 接続2", EvidenceText.Build(lines, 0, null, 1_000_000), StringComparison.Ordinal);
        Assert.Contains("挙げていない", EvidenceText.Cited(lines, 0, null, [], 1, 8_000), StringComparison.Ordinal);
    }

    [Fact]
    public void VerifierSeqsAreReadAsIntegers()
    {
        Assert.Equal([143L, 144L], BlindVerifier.Seqs(JsonNode.Parse("[143, 144, 144, \"x\", 1.5]")));
        Assert.Empty(BlindVerifier.Seqs(null));
    }

    [Fact]
    public void ThePromptShowsTheClaimTheCitedRecordsAndTheEvidence()
    {
        var prompt = Arbiter.Prompt("ルール", "# 仕込んだ校正用バグ\n\n- 説明：対決の勝敗が逆", new BlindVerdict("bug", "seq 147 で勝敗が逆", [147]), "▶ 147 …", "147 …");
        Assert.Contains("ルール", prompt, StringComparison.Ordinal);
        Assert.Contains("対決の勝敗が逆", prompt, StringComparison.Ordinal);
        Assert.Contains("根拠の seq：147", prompt, StringComparison.Ordinal);
        Assert.Contains("seq 147 で勝敗が逆", prompt, StringComparison.Ordinal);
        Assert.Contains("▶ 147", prompt, StringComparison.Ordinal);
    }

    private static JsonObject Row(string seed, bool? detected, string verdict, string? match = null)
    {
        var row = new JsonObject { ["seed"] = seed, ["verdict"] = verdict };
        if (detected is { } d)
        {
            row["explore_detected"] = d;
        }

        if (match != null)
        {
            row["reason_match"] = new JsonObject { ["decision"] = match, ["reason"] = "…" };
        }

        return row;
    }

    [Fact]
    public void OnlyFlagsWhoseReasonMatchesTheSeedAreCounted()
    {
        var rows = new[]
        {
            Row("base", null, "bug"),                       // パッチなしは数えない
            Row("seed-001", true, "bug", "match"),
            Row("seed-002", false, "bug", "match"),
            Row("seed-003", false, "bug", "no_match"),      // 読み違い（deadline の計算など）
            Row("seed-004", false, "bug", "unclear"),
            Row("seed-005", false, "bug", "error"),         // 仲裁役が動かなかった：数えない
            Row("seed-006", false, "no_bug"),
            Row("seed-007", false, "unknown"),              // 判定できなかったものは分母にも入れない
        };
        var checkedTally = VerifierSensitivity.Tally(rows, checkReasons: true);
        Assert.Equal(new VerifierTally(AllTotal: 6, AllFlagged: 2, MissedTotal: 5, MissedFlagged: 1, AllFlaggedRaw: 5, MissedFlaggedRaw: 4), checkedTally);

        // 代役（機械判定）は理由を確かめない：「誤り」と言ったものをそのまま数える
        var raw = VerifierSensitivity.Tally(rows, checkReasons: false);
        Assert.Equal(5, raw.AllFlagged);
        Assert.Equal(4, raw.MissedFlagged);
    }

    [Fact]
    public void AiMeasurementsWithoutCheckedReasonsAreNotCumulated()
    {
        var dir = Path.Combine(_workspace.DataDir, "calibration");
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "verifier.jsonl"),
        [
            // 理由を確かめていない AI の測定（以前の版）：数えない
            """{"agent":"claude-code","all_total":22,"all_flagged":19,"missed_total":11,"missed_flagged":10}""",
            """{"agent":"claude-code","all_total":5,"all_flagged":3,"missed_total":3,"missed_flagged":1,"reason_checked":true}""",
            """{"agent":"claude-code","all_total":9,"all_flagged":9,"missed_total":9,"missed_flagged":9,"reason_checked":true,"excluded":true}""",
            // 代役は理由の照合なしで数える（従来どおり）
            """{"agent":"scripted","all_total":4,"all_flagged":1,"missed_total":2,"missed_flagged":0}""",
        ]);
        var ai = VerifierSensitivity.Cumulative(_workspace, "claude-code");
        Assert.NotNull(ai);
        Assert.Equal(5, ai.Value.AllTotal);
        Assert.Equal(3, ai.Value.MissedTotal);
        Assert.Equal(4, VerifierSensitivity.Cumulative(_workspace, "scripted")?.AllTotal);
    }

    [Fact]
    public void ResolvedNumbersReflectTheMeasurement()
    {
        var m = new VerifierMeasurement("000300-verifier-measure", DateTimeOffset.UnixEpoch, "claude-code", 21, 9, 9, 2, [], "unknown", true, 14, 4);
        var text = VerifierSensitivity.Describe(m);
        Assert.Contains("見落とした校正用バグの証拠で 2/9", text, StringComparison.Ordinal);
        Assert.Contains("理由が校正用バグと合うものだけを数えた", text, StringComparison.Ordinal);
        Assert.Contains("見落としたもので 4、すべてで 14", text, StringComparison.Ordinal);
    }

    private static JsonObject Sampled(string report, string verdict, string? decision = null, string by = "arbiter:opus")
    {
        var row = new JsonObject { ["target"] = "card:1/" + report, ["report"] = report, ["verifier_verdict"] = verdict };
        if (decision != null)
        {
            row["resolution"] = new JsonObject { ["decision"] = decision, ["reason"] = "…", ["by"] = by };
        }

        return row;
    }

    [Fact]
    public void SampleCountsConfirmedAndPendingButNotRefutedFlags()
    {
        var rows = new[]
        {
            Sampled("E001", "bug", "refuted"),     // 記録では playerIndex は同じ（読み違い）
            Sampled("E002", "bug", "confirmed"),   // 記録で裏付けられた
            Sampled("E003", "bug", "undecided"),   // 人間の判断待ち：誤りに数える
            Sampled("E004", "bug"),                // 仲裁役の判断がない（代役の所見など）：誤りに数える
            Sampled("E005", "bug", "error"),       // 仲裁役が動かなかった：誤りに数える
            Sampled("E006", "no_bug"),
            Sampled("E007", "no_bug", "confirmed", "human"), // 人間の監査で誤りが見つかった
            Sampled("E008", "unknown"),
        };
        var tally = SampleOutcome.Tally(rows);
        Assert.Equal(new SampleTally(Flagged: 5, Confirmed: 2, Refuted: 1, Pending: 3), tally);
        Assert.Equal(5, tally.Errors);
        Assert.Equal(SampleRowStatus.NotError, SampleOutcome.Status(rows[0]));
        Assert.Equal(SampleRowStatus.Pending, SampleOutcome.Status(rows[2]));
        Assert.Equal(SampleRowStatus.Error, SampleOutcome.Status(rows[6]));
        Assert.Contains("読み違い 1 件、判断待ち 3 件", SampleOutcome.Describe(tally), StringComparison.Ordinal);
    }

    [Fact]
    public void TheUpperBoundUsesTheResolvedErrors()
    {
        Assert.Null(SampleOutcome.Upper(0, 0, 0.95, 0.9));
        Assert.Equal(1.0, SampleOutcome.Upper(0, 10, 0.95, 0));
        // 読み違いを除くと、同じ件数でも上限は下がる
        var withFlags = SampleOutcome.Upper(2, 20, 0.95, 0.9);
        var resolved = SampleOutcome.Upper(0, 20, 0.95, 0.9);
        Assert.NotNull(withFlags);
        Assert.NotNull(resolved);
        Assert.True(resolved < withFlags);
        Assert.Equal(Custos.Statistics.Proportions.ErrorRateUpperBound(0, 20, 0.95, 0.9), resolved);
    }
}
