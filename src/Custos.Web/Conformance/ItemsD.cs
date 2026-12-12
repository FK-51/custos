using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Custos.Core.Conformance;
using Custos.Core.Config;
using Custos.Core.Judging;
using Custos.Core.Util;
using Custos.Web.Lab;
using Custos.Web.Records;
using Microsoft.Data.Sqlite;

namespace Custos.Web.Conformance;

/// <summary>D-3（能力依存）：バグ注入を有効にすると、実際に挙動が変わること（カナリアが成立するかの確認）。</summary>
public sealed class D3FaultInjection : WebItem
{
    /// <inheritdoc />
    public override ConformanceItemInfo Info { get; } = new("D-3", ConformanceCategory.D, ItemKind.Capability, "共通", "バグ注入を有効にすると、実際に挙動が変わる", "第17.3節 D、第19.4節", "fault_injection");

    /// <inheritdoc />
    public override async Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var lab = LabOf(context);

        // プロキシ側の注入（アプリのコードを触らない。第19.4節）：遅延を注入し、応答が遅くなることを確かめる
        var client = await lab.ClientAsync(1, cancellationToken).ConfigureAwait(false);
        async Task<double> MeasureAsync()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await client.CallAsync("probe.http", new JsonObject { ["url"] = lab.PublicUrl.ToString(), ["timeout_ms"] = 10000 }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return watch.Elapsed.TotalMilliseconds;
        }

        var normal = await MeasureAsync().ConfigureAwait(false);
        var rules = lab.ReadRules();
        rules["rules"] = new JsonArray(new JsonObject { ["name"] = "d3-delay", ["action"] = "delay", ["ms"] = 1500, ["match"] = new JsonObject { ["path_prefix"] = "/" } });
        await lab.WriteRulesAsync(rules).ConfigureAwait(false);
        await Task.Delay(800, cancellationToken).ConfigureAwait(false);
        var injected = await MeasureAsync().ConfigureAwait(false);
        rules["rules"] = new JsonArray();
        await lab.WriteRulesAsync(rules).ConfigureAwait(false);
        await Task.Delay(800, cancellationToken).ConfigureAwait(false);
        var restored = await MeasureAsync().ConfigureAwait(false);
        var path = Write(context, "d3-fault", new JsonObject { ["normal_ms"] = normal, ["injected_ms"] = injected, ["restored_ms"] = restored });
        var ok = injected - normal > 1000 && restored < injected - 1000;
        return ok
            ? Pass($"プロキシで注入した遅延が効き（{N(normal)} ms → {N(injected)} ms）、外すと戻りました（{N(restored)} ms）", [new Evidence("計測", Rel(context, path))])
            : Fail($"注入した異常が効きませんでした（{N(normal)} ms → {N(injected)} ms → {N(restored)} ms）", [new Evidence("計測", Rel(context, path))]);
    }
}

/// <summary>D-4（能力依存）：解析の外部コンポーネントが、既知の見本で検出し、正常な見本では反応しないこと（第12.8節）。</summary>
public sealed class D4Analyzers : WebItem
{
    /// <inheritdoc />
    public override ConformanceItemInfo Info { get; } = new("D-4", ConformanceCategory.D, ItemKind.Capability, "共通", "解析の外部コンポーネントが、見本で検出し、正常な見本で反応しない", "第17.3節 D、第12.8節", "analyzer");

    /// <inheritdoc />
    public override async Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var lab = LabOf(context);
        var analyzer = new Analysis.AnalyzerComponent(lab.Docker, context.Workspace);
        if (!await analyzer.AvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            return Skip("解析の外部コンポーネント（custos-analyzer-image）を使っていない");
        }

        var check = await analyzer.SelfCheckAsync(cancellationToken).ConfigureAwait(false);
        var path = Write(context, "d4-analyzer", check);
        var ok = check["positives_detected"]?.GetValue<bool>() == true && check["negatives_clean"]?.GetValue<bool>() == true;
        return ok
            ? Pass($"解析の外部コンポーネント（{check["version"]}）は、崩れた見本を検出し、正常な見本には反応しませんでした", [new Evidence("見本での確認", Rel(context, path))])
            : Fail("解析の外部コンポーネントの陽性・陰性の確認に失敗しました", [new Evidence("見本での確認", Rel(context, path))]);
    }
}
