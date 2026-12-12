using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Util;
using YamlDotNet.RepresentationModel;

namespace Custos.Core.Onboarding;

/// <summary>変更の向き（作業指示書 付録C、設計書 第24.13節）。</summary>
public enum DraftDirection
{
    /// <summary>厳しくする（見るだけで承認できる）。</summary>
    Tighten,

    /// <summary>厳しさを変えない（宣言がないときと同じ扱い、配管の値）。</summary>
    Neutral,

    /// <summary>緩める（理由を書いて承認する。間違えると見逃しになる）。</summary>
    Loosen,
}

/// <summary>下書きの項目の状態。</summary>
public enum DraftStatus
{
    /// <summary>未処理（採るか捨てるかを決めていない）。</summary>
    Pending,

    /// <summary>採用（config/ と scenarios/ に書き足した）。</summary>
    Accepted,

    /// <summary>不採用。</summary>
    Rejected,

    /// <summary>人間が決める（観測からは決まらない。可視性の交差の組など）。採るか捨てるかの対象ではなく、宣言を書く。</summary>
    Decide,
}

/// <summary>
/// 下書きの項目（設計書 第24.10節、作業指示書 タスク6）。
/// Id は書き先と中身から決まる値（draft を回し直したときに、前の判断を引き継ぐ）。
/// File と Path は書き先（例：authority.yaml、state.view.my_hands.visibility）。Value は書き足す値（YAML の1行の形）。
/// Basis は根拠の種類（schema、observation、code、rules、ai）。Certainty は確かさ（certain、estimated、ai）。
/// Evidence は証拠（記録の seq、またはファイルと行）。秘密の値は書かない。
/// </summary>
public sealed record DraftItem(
    string Id,
    string File,
    string Path,
    string Value,
    DraftDirection Direction,
    IReadOnlyList<string> Basis,
    string Certainty,
    IReadOnlyList<string> Evidence,
    DraftStatus Status,
    string Summary)
{
    /// <summary>判断の理由（accept の --reason、reject の理由）。</summary>
    public string? Reason { get; init; }

    /// <summary>先に取り込む必要のある項目（例：可視性の書き先の状態キー）。accept は一緒に取り込む。</summary>
    public IReadOnlyList<string> Requires { get; init; } = [];

    /// <summary>根拠にした宣言がルールの説明（人間が書いたもの）にないか。仕様の層で、コードや観測だけを根拠にした項目に付ける（第24.8節）。</summary>
    public bool WithoutRulesBasis => !Basis.Contains("rules", StringComparer.Ordinal) && IsSpecLayer;

    /// <summary>仕様の層の項目か（可視性、局面、入力、送信の路、所有者、不変条件）。</summary>
    public bool IsSpecLayer => File is "authority.yaml" or "invariants.yaml";

    /// <summary>書き先と中身から決まる ID。</summary>
    public static string MakeId(string file, string path, string value) =>
        "d-" + Hashing.Sha256Hex($"{file}\n{path}\n{value}")[..10];
}

/// <summary>下書きの一覧（&lt;verify-repo&gt;/drafts/index.yaml）。</summary>
public sealed record DraftIndex(DateTimeOffset GeneratedAt, IReadOnlyList<string> Sessions, IReadOnlyList<DraftItem> Items)
{
    /// <summary>空の一覧。</summary>
    public static readonly DraftIndex Empty = new(DateTimeOffset.MinValue, [], []);

    /// <summary>置き場所。</summary>
    public static string PathIn(string verifyRepo) => System.IO.Path.Combine(verifyRepo, "drafts", "index.yaml");

    /// <summary>未処理の項目の数（「導入中」を外す条件の一つ。人間が決める組も含める）。</summary>
    public int Unprocessed => Items.Count(i => i.Status is DraftStatus.Pending or DraftStatus.Decide);

    /// <summary>読む（なければ空）。</summary>
    public static DraftIndex Load(string verifyRepo)
    {
        var path = PathIn(verifyRepo);
        if (!System.IO.File.Exists(path))
        {
            return Empty;
        }

        var root = ConfigDefaults.Load(System.IO.File.ReadAllText(path), "drafts/index.yaml") as YamlMappingNode ?? new YamlMappingNode();
        string? Str(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var n) && n is YamlScalarNode s ? s.Value : null;
        IReadOnlyList<string> List(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var n) && n is YamlSequenceNode seq
            ? seq.Children.OfType<YamlScalarNode>().Select(c => c.Value ?? string.Empty).ToList()
            : [];
        var items = new List<DraftItem>();
        if (root.Children.TryGetValue(new YamlScalarNode("items"), out var itemsNode) && itemsNode is YamlSequenceNode sequence)
        {
            foreach (var entry in sequence.Children.OfType<YamlMappingNode>())
            {
                items.Add(new DraftItem(
                    Str(entry, "id") ?? string.Empty,
                    Str(entry, "file") ?? string.Empty,
                    Str(entry, "path") ?? string.Empty,
                    Str(entry, "value") ?? string.Empty,
                    Enum.TryParse<DraftDirection>(Str(entry, "direction"), true, out var d) ? d : DraftDirection.Loosen,
                    List(entry, "basis"),
                    Str(entry, "certainty") ?? "estimated",
                    List(entry, "evidence"),
                    Enum.TryParse<DraftStatus>(Str(entry, "status"), true, out var st) ? st : DraftStatus.Pending,
                    Str(entry, "summary") ?? string.Empty) { Reason = Str(entry, "reason"), Requires = List(entry, "requires") });
            }
        }

        var at = DateTimeOffset.TryParse(Str(root, "generated_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.MinValue;
        return new DraftIndex(at, List(root, "sessions"), items);
    }

    /// <summary>書く。</summary>
    public void Save(string verifyRepo)
    {
        var path = PathIn(verifyRepo);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path) ?? verifyRepo);
        System.IO.File.WriteAllText(path, ToYaml());
    }

    /// <summary>YAML にする（人が読んで、採るか捨てるかを決められる形）。</summary>
    public string ToYaml()
    {
        var builder = new StringBuilder();
        builder.AppendLine("# 下書きの一覧（custos draft が作る。設計書 第24.10節、第24.13節）。config/ としては読まない。");
        builder.AppendLine("# 採るときは custos draft accept <ID>（緩める項目は --reason が要る）、捨てるときは custos draft reject <ID> --reason <理由>。");
        builder.AppendLine("version: 1");
        builder.AppendLine(CultureInfo.InvariantCulture, $"generated_at: {GeneratedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}");
        builder.AppendLine("sessions: " + ConfigDefaults.Flow(Seq(Sessions)));
        builder.AppendLine(Items.Count == 0 ? "items: []" : "items:");
        foreach (var item in Items)
        {
            builder.AppendLine("  - id: " + item.Id);
            builder.AppendLine("    summary: " + Quote(item.Summary));
            builder.AppendLine("    file: " + item.File);
            builder.AppendLine("    path: " + Quote(item.Path));
            builder.AppendLine("    value: " + Quote(item.Value));
            builder.AppendLine("    direction: " + item.Direction.ToString().ToLowerInvariant());
            builder.AppendLine("    basis: " + ConfigDefaults.Flow(Seq(item.Basis)));
            builder.AppendLine("    certainty: " + item.Certainty);
            builder.AppendLine("    evidence: " + ConfigDefaults.Flow(Seq(item.Evidence)));
            builder.AppendLine("    status: " + item.Status.ToString().ToLowerInvariant());
            if (item.Requires.Count > 0)
            {
                builder.AppendLine("    requires: " + ConfigDefaults.Flow(Seq(item.Requires)));
            }
            if (item.Reason != null)
            {
                builder.AppendLine("    reason: " + Quote(item.Reason));
            }
        }

        return builder.ToString();
    }

    private static YamlSequenceNode Seq(IEnumerable<string> values) => new(values.Select(v => (YamlNode)new YamlScalarNode(v)));

    private static string Quote(string text) => ConfigDefaults.Flow(new YamlScalarNode(text) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted });

    /// <summary>
    /// 新しく作った下書きに、前の判断を引き継ぐ（ID が同じものは状態と理由をそのまま）。
    /// 返り値は、引き継いだ一覧と、増えた・消えた項目の ID。採用・不採用にした項目は、作り直しで出なくなっても残す。
    /// </summary>
    public static (DraftIndex Index, IReadOnlyList<string> Added, IReadOnlyList<string> Removed) Carry(DraftIndex previous, DraftIndex fresh)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(fresh);
        var old = previous.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var items = new List<DraftItem>();
        var added = new List<string>();
        foreach (var item in fresh.Items)
        {
            if (old.TryGetValue(item.Id, out var before) && before.Status is DraftStatus.Accepted or DraftStatus.Rejected)
            {
                items.Add(item with { Status = before.Status, Reason = before.Reason });
            }
            else
            {
                items.Add(item);
                if (!old.ContainsKey(item.Id))
                {
                    added.Add(item.Id);
                }
            }
        }

        var freshIds = fresh.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var removed = previous.Items.Where(i => !freshIds.Contains(i.Id)).ToList();
        items.AddRange(removed.Where(i => i.Status is DraftStatus.Accepted or DraftStatus.Rejected));
        return (fresh with { Items = items }, added, removed.Where(i => i.Status is DraftStatus.Pending or DraftStatus.Decide).Select(i => i.Id).ToList());
    }
}

/// <summary>
/// 「導入中」（設計書 第17.5節、第24.11節）。仕様の宣言が揃うまでは、レベルとは別に「導入中」と表示し、リリース判定を出さない。
/// 外す条件は三つ：authority.yaml があること、「宣言待ち」の指摘が0件であること、下書きに未処理の項目がないこと。
/// </summary>
public sealed record OnboardingStatus(bool Onboarding, IReadOnlyList<string> Reasons, int PendingDeclarations, int UnprocessedDrafts, string? PendingSource)
{
    /// <summary>判定する。宣言待ちの件数は、最新の結果（pending-declarations.json のある実行）から読む。</summary>
    public static OnboardingStatus Evaluate(ConfigSet config, string verifyRepo, string resultsDir)
    {
        ArgumentNullException.ThrowIfNull(config);
        var reasons = new List<string>();
        if (!config.AuthorityDeclared)
        {
            reasons.Add("authority.yaml がない");
        }

        var (pending, source) = LatestPendingDeclarations(resultsDir);
        if (pending > 0)
        {
            reasons.Add($"宣言待ちの指摘が {pending} 件ある（{source}）");
        }
        else if (source == null)
        {
            reasons.Add("宣言待ちを数えた結果がない（custos stage1 か custos judge を実行する）");
        }

        var drafts = DraftIndex.Load(verifyRepo).Unprocessed;
        if (drafts > 0)
        {
            reasons.Add($"下書きに未処理の項目が {drafts} 件ある（custos draft list --pending）");
        }

        return new OnboardingStatus(reasons.Count > 0, reasons, pending, drafts, source);
    }

    /// <summary>最新の宣言待ちの件数（指摘の数）と、その実行。</summary>
    public static (int Count, string? Run) LatestPendingDeclarations(string resultsDir)
    {
        var runs = System.IO.Path.Combine(resultsDir, "runs");
        if (!System.IO.Directory.Exists(runs))
        {
            return (0, null);
        }

        foreach (var dir in System.IO.Directory.GetDirectories(runs).OrderDescending(StringComparer.Ordinal))
        {
            var file = System.IO.Path.Combine(dir, "pending-declarations.json");
            if (System.IO.File.Exists(file))
            {
                var list = JsonNode.Parse(System.IO.File.ReadAllText(file)) as JsonArray ?? [];
                return (list.OfType<JsonObject>().Sum(p => p["findings"]?.GetValue<int>() ?? 0), System.IO.Path.GetFileName(dir));
            }
        }

        return (0, null);
    }
}
