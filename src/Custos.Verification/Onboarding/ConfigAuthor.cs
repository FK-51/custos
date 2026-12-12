using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Agents;
using Custos.Core.Onboarding;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Verification.Agents;
using Custos.Verification;
using Custos.Core.Foundations;

namespace Custos.Verification.Onboarding;

/// <summary>
/// 設定作成役（設計書 第12.6節の役割の表、第18.9節、第24.9〜24.10節、作業指示書 タスク10）。
/// 起動はほかの役と同じ手順（サンドボックスのコンテナの中。指示のファイルを隠す。設定と記憶は毎回作り直す）。
/// 見せる範囲：アプリのコードは読むだけ（作業用の複製）。判定器、判定用データ、テスト用API、DB は渡さない。検証設定は、必要な部分を依頼の文に写して読ませるだけ。
/// 書き込みは許さない：答えは決まった形の JSON で返させ、フレームワークが書式を検査してから drafts/ に移す（受け渡し）。
/// </summary>
public static class ConfigAuthor
{
    /// <summary>役の名前（agents.yaml）。</summary>
    public const string Role = "config_author";

    /// <summary>アプリのコードを読む道具（読むだけ。シェルも書き込みも渡さない）。</summary>
    public static readonly IReadOnlyList<AgentTool> ReadCode = [AgentTool.Read, AgentTool.Search];

    /// <summary>役の指示（どの使い方でも共通）。</summary>
    public const string SystemPrompt = """
        あなたは Custos の設定作成役です。検証の対象のアプリを、検証環境に最初に繋ぐための設定の下書きを作ります。
        - 作るのは下書きだけです。採るかどうかは人間が決めます。
        - アプリのコードは読むだけです（作業用の複製）。書き換えたり、コマンドを実行したりしません。
        - 項目ごとに、根拠（ルールの説明のファイルと行、またはコードのファイルと行）を必ず書いてください。根拠のない推測は書かないでください。
        - 確かめられないことは、書かずに「未確認」として理由を書いてください。
        - 答えは、指定された形の JSON だけで返してください。
        """;

    /// <summary>
    /// 動かす。agent が代役（scripted）なら AI を使わず null を返す（呼び出し側が決まった出力を使う）。
    /// 返り値は、書式を検査する前の JSON と、失敗の理由。
    /// </summary>
    public static async Task<(JsonObject? Output, string? Error)> RunAsync(IPlatform platform, Run run, RoleAgent agent, string task, string prompt, string schema, bool readCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.IsScripted)
        {
            return (null, null);
        }

        var launcher = AgentLaunchers.Create(platform, agent.Agent);
        if (launcher.Unavailable() is { } reason)
        {
            return (null, reason);
        }

        var dir = Path.Combine(run.Dir, "config-author");
        Directory.CreateDirectory(dir);
        var transcript = Path.Combine(dir, $"{task}-{DateTimeOffset.UtcNow:HHmmssfff}.txt");
        var result = await launcher.RunAsync(new AgentRunRequest(Role, agent.Model, SystemPrompt, readCode ? ReadCode : AgentTools.None, schema, prompt, transcript), cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            return (null, result.Error ?? "設定作成役が答えを返しませんでした");
        }

        return (result.Structured as JsonObject, result.Structured is JsonObject ? null : "答えが JSON のオブジェクトではありません");
    }

    /// <summary>AI が遊ぶ観測の、1手ごとの答えの形。</summary>
    public const string PlaySchema = """
        {"type":"object","properties":{"index":{"type":"integer","description":"押す候補の番号。押すものがなければ -1"},"value":{"type":"string","description":"入力欄に入れる文字（入力欄のときだけ）"},"reason":{"type":"string"}},"required":["index","reason"]}
        """;

    /// <summary>
    /// AI が遊ぶ観測（observe --driver ai）：画面だけを見せて遊ばせる。アプリのコードは見せない（道具を渡さない）。
    /// 毎手、画面の文字と押せる候補を渡し、どれを押すかを答えさせる。代役（scripted）は、まだ押していない最初の候補を押す。
    /// </summary>
    public static async Task<Observation> PlayAsync(IPlatform platform, Run run, RoleAgent agent, TimeSpan duration, int maxSteps, Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(log);
        var id = Observation.NewId("ai");
        var dir = Path.Combine(Observation.Root(platform.Workspace.DataDir), id);
        Directory.CreateDirectory(dir);
        var from = platform.Foundation.TrafficSeq() + 1;
        var started = DateTimeOffset.UtcNow;
        var browser = await platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
        string[] pages = ["ai-a", "ai-b"];
        foreach (var page in pages)
        {
            await browser.CallAsync("page.open", new JsonObject { ["page"] = page, ["url"] = ObservedMessages.Entry(platform).ToString() }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        }

        var pressed = new HashSet<string>(StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow + duration;
        var steps = 0;
        var history = new List<string>();
        while (steps < maxSteps && DateTimeOffset.UtcNow < deadline)
        {
            var page = pages[steps % pages.Length];
            var listed = await browser.CallAsync("page.eval", new JsonObject { ["page"] = page, ["script"] = ClickerPolicy.CandidatesScript }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            var candidates = ClickerPolicy.Parse(listed?["result"]);
            var screen = await browser.CallAsync("page.eval", new JsonObject { ["page"] = page, ["script"] = "document.body ? document.body.innerText.slice(0, 1500) : ''" }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            steps++;
            if (candidates.Count == 0)
            {
                continue;
            }

            int index;
            string? value = null;
            string reason;
            if (agent.IsScripted)
            {
                index = candidates.Select((c, i) => (c, i)).FirstOrDefault(p => !pressed.Contains(page + p.c.Selector)).i;
                value = candidates[index].Kind == "input" ? ClickerPolicy.DummyTexts[steps % ClickerPolicy.DummyTexts.Count] : null;
                reason = "代役：まだ押していない最初の候補";
            }
            else
            {
                var prompt = new StringBuilder();
                prompt.AppendLine(CultureInfo.InvariantCulture, $"二人の利用者（{string.Join("、", pages)}）で、このアプリを最後まで遊んでください。いまは {page} の番です。");
                prompt.AppendLine("画面の文字：");
                prompt.AppendLine(screen?["result"]?.ToString() ?? string.Empty);
                prompt.AppendLine("押せる候補（番号、種類、文字、入力済みか）：");
                for (var i = 0; i < candidates.Count; i++)
                {
                    prompt.AppendLine(CultureInfo.InvariantCulture, $"[{i}] {candidates[i].Kind} \"{candidates[i].Text}\"{(candidates[i].Filled ? "（入力済み）" : string.Empty)}");
                }

                prompt.AppendLine("これまでの操作：" + string.Join(" / ", history.TakeLast(8)));
                var (output, error) = await RunAsync(platform, run, agent, "play", prompt.ToString(), PlaySchema, readCode: false, cancellationToken).ConfigureAwait(false);
                if (output == null)
                {
                    log("設定作成役が答えませんでした（観測を止めます）：" + error);
                    break;
                }

                index = output["index"]?.GetValue<int>() ?? -1;
                value = output["value"]?.ToString();
                reason = output["reason"]?.ToString() ?? string.Empty;
                if (index < 0 || index >= candidates.Count)
                {
                    continue;
                }
            }

            var target = candidates[index];
            pressed.Add(page + target.Selector);
            try
            {
                if (target.Kind == "input")
                {
                    await browser.CallAsync("page.fill", new JsonObject { ["page"] = page, ["selector"] = target.Selector, ["value"] = value ?? "x", ["timeout_ms"] = 5000 }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await browser.CallAsync("page.click", new JsonObject { ["page"] = page, ["selector"] = target.Selector, ["timeout_ms"] = 5000 }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
            }
            catch (CustosException e)
            {
                reason += "（押せなかった：" + e.Message[..Math.Min(80, e.Message.Length)] + "）";
            }

            history.Add($"{page}:{target.Kind} \"{target.Text}\"");
            await File.AppendAllTextAsync(Path.Combine(dir, "actions.jsonl"), new JsonObject { ["step"] = steps, ["page"] = page, ["kind"] = target.Kind, ["text"] = target.Text, ["value"] = value, ["reason"] = reason }.ToJsonString() + "\n", cancellationToken).ConfigureAwait(false);
            await platform.SettleAsync(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }

        var observation = new Observation(id, "ai", null, platform.Foundation.SessionId, Path.Combine(platform.Workspace.RecordsDir, platform.Foundation.SessionId), from, platform.Foundation.TrafficSeq(), started, DateTimeOffset.UtcNow, steps, $"設定作成役（{agent.Label}）が遊んだ", Observation.RawRange);
        observation.Save(platform.Workspace.DataDir);
        return observation;
    }
}
