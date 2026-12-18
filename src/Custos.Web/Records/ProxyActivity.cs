using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Custos.Web.Records;

/// <summary>記録用のプロキシの状態（activity.json）。LastSeq は生の記録の最後の通し番号。</summary>
public sealed record ProxyActivity(DateTimeOffset LastActivity, long LastSeq, int OpenConnections, int OpenWebSockets, int Inflight)
{
    /// <summary>記録の置き場所の activity.json を読む（書きかけのときは少し待って読み直す）。</summary>
    public static ProxyActivity Read(string recordsDir)
    {
        var path = Path.Combine(recordsDir, "activity.json");
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return new ProxyActivity(DateTimeOffset.MinValue, 0, 0, 0, 0);
                }

                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject node)
                {
                    continue;
                }

                return new ProxyActivity(
                    DateTimeOffset.Parse(node["last_activity"]?.GetValue<string>() ?? "0001-01-01T00:00:00Z", CultureInfo.InvariantCulture),
                    node["raw_last_seq"]?.GetValue<long>() ?? 0,
                    node["open_connections"]?.GetValue<int>() ?? 0,
                    node["open_websockets"]?.GetValue<int>() ?? 0,
                    node["inflight"]?.GetValue<int>() ?? 0);
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException)
            {
                Thread.Sleep(10);
            }
        }

        return new ProxyActivity(DateTimeOffset.MinValue, 0, 0, 0, 0);
    }
}
