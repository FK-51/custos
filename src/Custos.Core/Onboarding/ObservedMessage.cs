using System.Text.Json.Nodes;

namespace Custos.Core.Onboarding;

/// <summary>
/// 観測した通信の1件を、プラットフォームに依らない形にしたもの（下書きと、宣言なしで回る検査の材料。設計書 第24.10節、第24.11節）。
/// Dir は c2s（利用者からサーバー）か s2c（サーバーから利用者）。Kind は event か ack（確認応答の返事）。
/// Event は、event ならイベント名、ack なら返事をしたイベント（c2s のイベントの名前。対応が分からなければ null）。
/// Party は、どの利用者の接続か（Socket.IO なら Engine.IO のセッション）。s2c なら受け手、c2s なら送り手。
/// Payload はイベントの引数（イベント名を除く）か、ack の値。At は記録の時刻。
/// </summary>
public sealed record ObservedMessage(long Seq, string Dir, string Kind, string? Event, string Party, JsonArray Payload, DateTimeOffset At)
{
    /// <summary>
    /// 値の路（JSONPath の形。配列の要素は [*]）と値を並べる。引数が1つのオブジェクトなら $.key、そうでなければ $[0].key の形。
    /// 値は葉（文字列、数、真偽値）と、文字列と数だけの配列（手札の配列のような値の組）。
    /// </summary>
    public IEnumerable<(string Path, JsonNode Value)> Values()
    {
        if (Payload.Count == 1 && Payload[0] is JsonObject single)
        {
            foreach (var pair in Walk(single, "$"))
            {
                yield return pair;
            }

            yield break;
        }

        for (var i = 0; i < Payload.Count; i++)
        {
            if (Payload[i] is { } node)
            {
                foreach (var pair in Walk(node, "$[" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]"))
                {
                    yield return pair;
                }
            }
        }
    }

    private static IEnumerable<(string Path, JsonNode Value)> Walk(JsonNode node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    if (child != null)
                    {
                        foreach (var pair in Walk(child, path + "." + key))
                        {
                            yield return pair;
                        }
                    }
                }

                break;
            case JsonArray array:
                if (array.Count > 0 && array.All(n => n is JsonValue))
                {
                    yield return (path, array);
                }

                foreach (var item in array)
                {
                    if (item != null)
                    {
                        foreach (var pair in Walk(item, path + "[*]"))
                        {
                            yield return pair;
                        }
                    }
                }

                break;
            case JsonValue:
                yield return (path, node);
                break;
        }
    }
}
