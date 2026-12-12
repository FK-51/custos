using System.Text.Json.Nodes;
using Custos.Core.Drivers;
using Custos.Core.Facts;
using Custos.Core.Util;

namespace Custos.Verification.Probes;

/// <summary>検査が利用者として送るときの補助（ドライバの契約で送る）。</summary>
public static class Send
{
    /// <summary>
    /// 正直な利用者の部品から、名前の付いた知らせ（確認応答を求めない）を送る。送れなければ例外（いままでの RPC の失敗と同じ扱い）。
    /// </summary>
    public static async Task EventAsync(IDriver driver, string user, string name, JsonArray args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(driver);
        var result = await driver.SendAsync(new DriverUser(user), new DriverInput(MessageChannel.Event, name, args.DeepClone()), cancellationToken).ConfigureAwait(false);
        if (result.Status != SendStatus.Sent)
        {
            throw new CustosException($"{user} から {name} を送れません：{result.Reason}");
        }
    }

    /// <summary>いまの最後の事実の通し番号（この後に届いたものを見るための起点）。</summary>
    public static long Cursor(IDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        var facts = driver.Facts(0);
        return facts.Count == 0 ? 0 : facts[^1].Seq;
    }
}
