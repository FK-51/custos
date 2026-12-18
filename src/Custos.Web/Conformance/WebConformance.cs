using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Conformance;
using Custos.Core.Foundations;
using Custos.Core.Util;
using Custos.Web.Docker;
using Custos.Web.Lab;

namespace Custos.Web.Conformance;

/// <summary>
/// Web 群の基盤の適合テスト（設計書 第17.3節のうち、Web 群に固有の項目）：異常の注入（D-3）、解析の外部コンポーネント（D-4）、隔離（E-1〜E-5）。
/// わざと壊す確認のうち、環境を作り直して壊すもの（プロキシ、出口、サンドボックスのマウント、ヘッダー）と、ブラウザのユーザーエージェントもここに置く。
/// </summary>
public sealed class WebFoundationConformance : IFoundationConformance
{
    private readonly Lab.Lab _lab;
    private readonly Action<string> _log;

    /// <summary>作る。</summary>
    public WebFoundationConformance(Lab.Lab lab, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(lab);
        _lab = lab;
        _log = log;
    }

    /// <inheritdoc />
    public IReadOnlyList<IConformanceItem> Items() =>
    [
        new D3FaultInjection(),
        new D4Analyzers(),
        new E1UserSideIsolation(),
        new E2NoExternalEgress(),
        new E3SandboxSeesNoRepos(),
        new E4NoMarkers(),
        new E5TestApiAbsent(),
    ];

    /// <inheritdoc />
    public IReadOnlyDictionary<string, IReadOnlyList<string>> BreakageExpectations { get; } = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        [Breaks.BypassProxy] = ["C-4", "E-1"],
        [Breaks.ExternalEgress] = ["E-2"],
        [Breaks.SandboxSeesVerifyRepo] = ["E-3"],
        [Breaks.ProxyAddsHeader] = ["E-4"],
        [Breaks.AutomationUserAgent] = ["E-4"],
    };

    /// <summary>壊し方に合わせて環境を作り直す（ネットワークやマウントを変える壊し方だけ）。</summary>
    public async Task PrepareAsync(IReadOnlySet<string> breakage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(breakage);
        var needed = breakage.Where(b => ComposeWriter.Breaks.NeedRecreate.Contains(b)).Order(StringComparer.Ordinal).ToList();
        var current = _lab.HasState ? _lab.State.Breakage.Where(b => ComposeWriter.Breaks.NeedRecreate.Contains(b)).Order(StringComparer.Ordinal).ToList() : null;
        if (current != null && current.SequenceEqual(needed, StringComparer.Ordinal))
        {
            return;
        }

        var build = _lab.HasState ? _lab.State.BuildKind : "production";
        var profile = _lab.HasState ? _lab.State.Profile : null;
        _log(needed.Count > 0 ? $"壊し方（{string.Join(", ", needed)}）に合わせて環境を作り直します" : "通常の環境に作り直します");
        await _lab.UpAsync(new UpOptions(build, needed.ToHashSet(StringComparer.Ordinal), profile, false, false), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Attach(ConformanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Add(_lab);
    }
}

/// <summary>Web 群の基盤の項目の共通部分。</summary>
public abstract class WebItem : IConformanceItem
{
    /// <inheritdoc />
    public abstract ConformanceItemInfo Info { get; }

    /// <inheritdoc />
    public abstract Task<ItemResult> RunAsync(ConformanceContext context, CancellationToken cancellationToken);

    /// <summary>検証環境（基盤の中身）。</summary>
    protected static Lab.Lab LabOf(ConformanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Get<Lab.Lab>();
    }

    /// <summary>検証環境（基盤とドライバ。ドライバの操作と宣言を使う項目のため）。</summary>
    protected static IPlatform PlatformOf(ConformanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Get<IPlatform>();
    }

    /// <summary>合格。</summary>
    protected ItemResult Pass(string summary, IEnumerable<Evidence>? evidence = null, IReadOnlyDictionary<string, string>? data = null) =>
        ItemResult.Passed(Info.Id, summary, evidence, data);

    /// <summary>不合格。</summary>
    protected ItemResult Fail(string summary, IEnumerable<Evidence>? evidence = null, IReadOnlyDictionary<string, string>? data = null) =>
        ItemResult.Failed(Info.Id, summary, evidence, data);

    /// <summary>対象外。</summary>
    protected ItemResult Skip(string summary) => ItemResult.Skipped(Info.Id, summary);

    /// <summary>証拠の JSON を書いて、その場所を返す。</summary>
    protected static string Write(ConformanceContext context, string name, JsonNode? node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Run.WriteText($"evidence/{name}.json", node?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null");
    }

    /// <summary>証拠の場所（実行のディレクトリからの相対パス）。</summary>
    protected static string Rel(ConformanceContext context, string path)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Path.GetRelativePath(context.Run.Dir, path);
    }

    /// <summary>
    /// コンテナの中で部品を呼ぶ（client、attacker、browser、ops）。client と attacker の probe.*（TCP、DNS、HTTP、ファイル）は、
    /// 利用者側のネットワークから確かめるために基盤が使う。
    /// </summary>
    protected static async Task<AgentSession> AgentAsync(ConformanceContext context, string role, CancellationToken cancellationToken)
    {
        var lab = LabOf(context);
        return role switch
        {
            "client" => await lab.ClientAsync(1, cancellationToken).ConfigureAwait(false),
            "attacker" => await lab.AttackerAsync(1, cancellationToken).ConfigureAwait(false),
            "browser" => await lab.BrowserAsync(1, context.IsBroken(Breaks.AutomationUserAgent), cancellationToken).ConfigureAwait(false),
            "ops" => await lab.OpsAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new CustosException($"知らない部品です：{role}"),
        };
    }

    /// <summary>数を文字列にする。</summary>
    protected static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
