using System.Text.Json.Nodes;
using Custos.Agent.Proxy;
using Custos.Drivers.WebSocketIO;

namespace Custos.Web.SocketIO.Tests;

/// <summary>
/// プロトコルの言葉の異常の規則（イベントの名前）を、ドライバが基盤のプロキシの形（正規表現と区切り）に直し、プロキシは読み解かずに当てる
/// （アダプタ適合キットの作業指示書 タスク3の2：プロキシからプロトコルの読み解きを外す）。
/// </summary>
public sealed class FaultRuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-rules-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private async Task<ProxyRuleSet> CompileAsync(string eventName, string dir)
    {
        await using var driver = new WebSocketIODriver(DriverInterpreterTests.Context(new DriverInterpreterTests.Traffic(), _dir));
        var rules = new JsonArray(new JsonObject { ["name"] = "r", ["action"] = "delay", ["ms"] = 10, ["match"] = new JsonObject { ["event"] = eventName, ["dir"] = dir } });
        var compiled = driver.CompileFaultRules(rules);
        Assert.NotNull(compiled[0]?["match"]?["message_regex"]);
        return ProxyRuleSet.Parse(new JsonObject { ["version"] = 1, ["rules"] = compiled }.ToJsonString());
    }

    [Fact]
    public async Task NamedEventRulesMatchEveryFormOfThatEventOnly()
    {
        var set = await CompileAsync("yourTurn", "s2c");
        Assert.Single(set.ForMessages("s2c", "42[\"yourTurn\",{\"now\":1}]"));
        Assert.Single(set.ForMessages("s2c", "42/admin,[\"yourTurn\"]"));
        Assert.Single(set.ForMessages("s2c", "4213[\"yourTurn\"]"));
        Assert.Single(set.ForMessages("s2c", "451-[\"yourTurn\",{\"_placeholder\":true,\"num\":0}]"));
        Assert.Empty(set.ForMessages("s2c", "42[\"anotherTurn\"]"));
        Assert.Empty(set.ForMessages("s2c", "43[\"yourTurn\"]"));
        Assert.Empty(set.ForMessages("s2c", "2"));
        Assert.Empty(set.ForMessages("c2s", "42[\"yourTurn\"]"));

        // ポーリングの本文：パケットの区切りで分けて、当たったものごとに1回
        Assert.Equal(2, set.ForMessages("s2c", "42[\"yourTurn\"]\u001e2\u001e42[\"yourTurn\",1]").Count());
    }

    [Fact]
    public async Task StarMatchesAnyNamedEventAndPlainRulesPassThrough()
    {
        var set = await CompileAsync("*", "s2c");
        Assert.Equal(2, set.ForMessages("s2c", "42[\"a\"]\u001e42[\"b\"]\u001e3").Count());
        Assert.Empty(set.ForMessages("s2c", "42[1,2]"));

        await using var driver = new WebSocketIODriver(DriverInterpreterTests.Context(new DriverInterpreterTests.Traffic(), _dir));
        var plain = new JsonArray(new JsonObject { ["name"] = "p", ["action"] = "status", ["status"] = 500, ["match"] = new JsonObject { ["path_prefix"] = "/socket.io", ["method"] = "POST" } });
        Assert.Equal(plain.ToJsonString(), driver.CompileFaultRules(plain).ToJsonString());

        // 直していないイベントの規則は、プロキシが当てない（読み解かない）
        var raw = ProxyRuleSet.Parse("""{"rules":[{"name":"e","action":"delay","ms":5,"match":{"event":"x","dir":"s2c"}}]}""");
        Assert.Empty(raw.Rules);
    }
}
