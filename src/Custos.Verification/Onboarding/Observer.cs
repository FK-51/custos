using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Custos.Core.Onboarding;
using Custos.Core.Util;
using Custos.Verification;
using Custos.Core.Foundations;

namespace Custos.Verification.Onboarding;

/// <summary>
/// 観測（custos observe。設計書 第24.10節の1、作業指示書 タスク5）。アプリを検証環境で動かし、通信をすべて記録する。
/// 記録の形式は段階0のものをそのまま使い、観測の範囲を Observation として残す。
/// </summary>
public sealed class Observer
{
    private readonly IPlatform _platform;
    private readonly Action<string> _log;

    /// <summary>作る。</summary>
    public Observer(IPlatform platform, Action<string> log)
    {
        _platform = platform;
        _log = log;
    }

    /// <summary>
    /// 機械的に押す（clicker）：ブラウザのコンテナで二人分の画面を別々のコンテキストで開き、押せるボタンやリンクを、
    /// 乱数の種から決まる順で選んで押す。入力欄にはダミーの文字を入れる。AI を使わないので費用はかからない。
    /// 押した操作の列は actions.jsonl に残す（同じ種で繰り返せる）。
    /// </summary>
    public async Task<Observation> ClickAsync(long seed, TimeSpan duration, int maxSteps, CancellationToken cancellationToken)
    {
        var id = Observation.NewId("clicker");
        var dir = Path.Combine(Observation.Root(_platform.Workspace.DataDir), id);
        Directory.CreateDirectory(dir);
        var actionsPath = Path.Combine(dir, "actions.jsonl");
        var from = _platform.Foundation.TrafficSeq() + 1;
        var started = DateTimeOffset.UtcNow;
        var browser = await _platform.Foundation.BrowserAsync(1, false, cancellationToken).ConfigureAwait(false);
        string[] pages = ["observer-a", "observer-b"];
        foreach (var page in pages)
        {
            await browser.CallAsync("page.open", new JsonObject { ["page"] = page, ["url"] = ObservedMessages.Entry(_platform).ToString() }, TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
        }

        var policy = new ClickerPolicy(seed);
        var deadline = DateTimeOffset.UtcNow + duration;
        var steps = 0;
        var idle = 0;
        while (steps < maxSteps && DateTimeOffset.UtcNow < deadline && idle < pages.Length * 3)
        {
            var page = pages[steps % pages.Length];
            var listed = await browser.CallAsync("page.eval", new JsonObject { ["page"] = page, ["script"] = ClickerPolicy.CandidatesScript }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            var action = policy.Next(ClickerPolicy.Parse(listed?["result"]));
            steps++;
            if (action == null)
            {
                idle++;
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                continue;
            }

            idle = 0;
            var before = _platform.Foundation.TrafficSeq();
            string? error = null;
            try
            {
                var method = action.Kind == "fill" ? "page.fill" : "page.click";
                var parameters = new JsonObject { ["page"] = page, ["selector"] = action.Selector, ["timeout_ms"] = 5000 };
                if (action.Value != null)
                {
                    parameters["value"] = action.Value;
                }

                await browser.CallAsync(method, parameters, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            catch (CustosException e)
            {
                // 押せなかった（画面が変わった、隠れたなど）。記録して次へ
                error = e.Message.Length > 200 ? e.Message[..200] : e.Message;
            }

            await _platform.SettleAsync(TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            var after = _platform.Foundation.TrafficSeq();
            var line = new JsonObject
            {
                ["step"] = steps,
                ["page"] = page,
                ["kind"] = action.Kind,
                ["selector"] = action.Selector,
                ["text"] = action.Text,
                ["value"] = action.Value,
                ["records"] = after - before,
                ["error"] = error,
            };
            await File.AppendAllTextAsync(actionsPath, line.ToJsonString() + "\n", cancellationToken).ConfigureAwait(false);
        }

        var observation = new Observation(id, "clicker", seed, _platform.Foundation.SessionId, Path.Combine(_platform.Workspace.RecordsDir, _platform.Foundation.SessionId), from, _platform.Foundation.TrafficSeq(), started, DateTimeOffset.UtcNow, steps, idle >= pages.Length * 3 ? "押せる要素がなくなったので止めた" : null, Observation.RawRange);
        observation.Save(_platform.Workspace.DataDir);
        _log($"観測 {id}：{steps} 回操作しました（記録 seq {from}〜{observation.ToSeq}）");
        return observation;
    }

    /// <summary>
    /// 人間が遊ぶ（human）：観測の間だけ、記録用のプロキシだけを、ホストの 127.0.0.1 の空いているポートに公開する。
    /// アプリのコンテナは閉じたネットワークに置いたまま。終わったら公開をやめ、公開用のネットワークを消す。
    /// waitForEnd は、人間が遊び終わるのを待つ（時間か、標準入力の Enter）。
    /// </summary>
    public async Task<Observation> HumanAsync(Func<Uri, CancellationToken, Task> waitForEnd, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(waitForEnd);
        var id = Observation.NewId("human");
        var from = _platform.Foundation.TrafficSeq() + 1;
        var started = DateTimeOffset.UtcNow;
        var port = FreePort();
        await _platform.Foundation.ExposeAsync(port, cancellationToken).ConfigureAwait(false);
        try
        {
            await waitForEnd(new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/"), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await _platform.Foundation.UnexposeAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var observation = new Observation(id, "human", null, _platform.Foundation.SessionId, Path.Combine(_platform.Workspace.RecordsDir, _platform.Foundation.SessionId), from, _platform.Foundation.TrafficSeq(), started, DateTimeOffset.UtcNow, 0, $"127.0.0.1:{port} に公開した", Observation.RawRange);
        observation.Save(_platform.Workspace.DataDir);
        return observation;
    }


    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
