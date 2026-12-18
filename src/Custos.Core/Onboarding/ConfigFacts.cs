using System.Globalization;
using Custos.Core.Config;

namespace Custos.Core.Onboarding;

/// <summary>設定の意味の差分の1件（作業指示書 タスク8、付録C）。Old と New は、ないとき null。</summary>
public sealed record FactChange(string Fact, string? Old, string? New, DraftDirection Direction, string Reason);

/// <summary>
/// 設定の意味を、比べられる事実の集まりにする（custos config diff と、draft accept の読み直しの確認）。
/// 事実の名前は「種類:対象」（例：visibility:view.my_hands、sent:yourTurn $.now.myHands、input:event ready）。
/// </summary>
public static class ConfigFacts
{
    /// <summary>作る。</summary>
    public static IReadOnlyDictionary<string, string> From(ConfigSet config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var facts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in config.State.Keys.Values)
        {
            facts["state:" + key.Name] = $"{key.Type} {key.Per} {key.Source.Kind}";
        }

        foreach (var (name, entry) in config.Authority.State)
        {
            facts["authority:" + name] = $"{entry.Authority} {entry.Validation.Kind} {entry.Scope}";
            if (entry.VisibilityDeclared && entry.Visibility is { } visibility)
            {
                facts["visibility:" + name] = visibility.ToString().ToLowerInvariant();
            }
        }

        if (config.Authority.Defaults.VisibilityDeclared && config.Authority.Defaults.Visibility is { } defaultVisibility)
        {
            facts["visibility:*"] = defaultVisibility.ToString().ToLowerInvariant();
        }

        foreach (var (name, input) in config.Authority.Inputs)
        {
            facts["input:" + name] = string.Join(",", input.Accepts.Order(StringComparer.Ordinal));
        }

        foreach (var (name, sent) in config.Authority.Sent)
        {
            foreach (var path in sent.Paths)
            {
                facts[$"sent:{name} {path}"] = "allowed";
            }
        }

        foreach (var (name, phase) in config.Authority.Phases)
        {
            foreach (var (role, events) in phase.Allowed)
            {
                facts[$"phase:{name} {role}"] = string.Join(",", events.Order(StringComparer.Ordinal));
            }
        }

        foreach (var (entity, owner) in config.Authority.Ownership)
        {
            facts["ownership:" + entity] = $"{owner.OwnerKey} read={string.Join(",", owner.Read)} write={string.Join(",", owner.Write)}";
        }

        foreach (var invariant in config.Invariants?.Invariants ?? [])
        {
            facts["invariant:" + invariant.Id] = $"{invariant.Kind} {invariant.Severity} {invariant.Stage} {invariant.Query ?? invariant.Builtin ?? invariant.DeltaKey}";
        }

        foreach (var key in config.Security?.SecretStateKeys ?? [])
        {
            facts["secret:" + key] = "declared";
        }

        foreach (var goal in config.Security?.Goals ?? [])
        {
            facts["goal:" + goal] = "declared";
        }

        var app = config.Environment.App;
        facts["environment:app"] = string.Create(CultureInfo.InvariantCulture, $"{app.Port} {app.ServerPort} {app.DataDir}/{app.DbFile} {app.SocketIoPath} {app.HealthPath}");
        return facts;
    }

    /// <summary>差分を、向き（緩める、厳しくする、変えない）に分ける（作業指示書 付録C。分からないものは緩める側）。</summary>
    public static IReadOnlyList<FactChange> Diff(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var changes = new List<FactChange>();
        foreach (var fact in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
        {
            before.TryGetValue(fact, out var old);
            after.TryGetValue(fact, out var @new);
            if (old == @new)
            {
                continue;
            }

            var (direction, reason) = Classify(fact, old, @new);
            changes.Add(new FactChange(fact, old, @new, direction, reason));
        }

        return changes;
    }

    private static readonly string[] VisibilityOrder = ["none", "owner", "members", "all"];

    private static (DraftDirection, string) Classify(string fact, string? old, string? @new)
    {
        var kind = fact[..fact.IndexOf(':', StringComparison.Ordinal)];
        switch (kind)
        {
            case "state":
                return @new != null && old == null ? (DraftDirection.Tighten, "状態キーを足す") : (DraftDirection.Loosen, @new == null ? "状態キーを消す" : "状態キーの読み方を変える");
            case "visibility":
                {
                    // 宣言がないときは「本人だけ」とみなす
                    var from = Array.IndexOf(VisibilityOrder, old ?? "owner");
                    var to = Array.IndexOf(VisibilityOrder, @new ?? "owner");
                    return to > from ? (DraftDirection.Loosen, "可視性を広げる") : to < from ? (DraftDirection.Tighten, "可視性を狭める") : (DraftDirection.Neutral, "宣言がないときと同じ扱い");
                }

            case "input":
                {
                    var o = (old ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                    var n = (@new ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                    return old == null || n.Except(o).Any() ? (DraftDirection.Loosen, "受け取ってよい値を足す") : @new == null ? (DraftDirection.Tighten, "入力の宣言を消す（受け取ってはいけない扱いになる）") : (DraftDirection.Tighten, "受け取ってよい値を減らす");
                }

            case "sent":
                return @new != null ? (DraftDirection.Loosen, "送ってよい路を足す") : (DraftDirection.Tighten, "送ってよい路を消す");
            case "phase":
                {
                    var o = (old ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                    var n = (@new ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                    return n.Except(o).Any() ? (DraftDirection.Loosen, "局面で許す操作を足す") : (DraftDirection.Tighten, "局面で許す操作を減らす");
                }

            case "invariant":
                return old == null ? (DraftDirection.Tighten, "不変条件を足す") : (DraftDirection.Loosen, @new == null ? "不変条件を消す" : "不変条件を変える（弱めたかもしれない）");
            case "secret":
            case "goal":
                return @new != null ? (DraftDirection.Tighten, "秘密の値・攻撃目標を足す") : (DraftDirection.Loosen, "秘密の値・攻撃目標を消す");
            case "environment":
                return (DraftDirection.Neutral, "配管の値（適合テストで確かめる）");
            case "authority":
                return old == null ? (DraftDirection.Neutral, "権威を宣言する（宣言がないときは最も厳しい扱い）") : (DraftDirection.Loosen, "権威・検証・影響の範囲を変える");
            default:
                return (DraftDirection.Loosen, "分からない変更は緩める側に倒す");
        }
    }

    /// <summary>下書きの項目が変える事実の名前の先頭（局面は送り手ごと、配管は値の組で、事実が1つに決まらないもの）。</summary>
    public static IReadOnlyList<string> ExpectedPrefixes(DraftItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item switch
        {
            { File: "authority.yaml" } when item.Path.StartsWith("phases.", StringComparison.Ordinal) => [$"phase:{item.Path["phases.".Length..]} "],
            { File: "environment.yaml" } => ["environment:"],
            _ => [],
        };
    }

    /// <summary>
    /// 下書きの項目が、副作用として変えてよい事実の名前の先頭（必須ではない）。可視性だけを書いた項目は、権威の項目を作るが、
    /// 権威・検証・影響の範囲は宣言がないときと同じ（最も厳しい側）なので、意味は変わらない。
    /// </summary>
    public static IReadOnlyList<string> AllowedPrefixes(DraftItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.File == "authority.yaml" && item.Path.StartsWith("state.", StringComparison.Ordinal) && item.Path.EndsWith(".visibility", StringComparison.Ordinal)
            ? ["authority:" + item.Path["state.".Length..^".visibility".Length]]
            : [];
    }

    /// <summary>下書きの項目が、取り込んだ後に増える事実（読み直しの確認に使う）。</summary>
    public static IReadOnlyDictionary<string, string?> Expected(DraftItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        switch (item.File)
        {
            case "state.yaml" when item.Path.StartsWith("state.", StringComparison.Ordinal):
                result["state:" + item.Path["state.".Length..]] = null;
                break;
            case "authority.yaml" when item.Path.StartsWith("state.", StringComparison.Ordinal) && item.Path.EndsWith(".visibility", StringComparison.Ordinal):
                result["visibility:" + item.Path["state.".Length..^".visibility".Length]] = item.Value;
                break;
            case "authority.yaml" when item.Path.StartsWith("inputs.", StringComparison.Ordinal):
                result["input:" + item.Path["inputs.".Length..]] = null;
                break;
            case "authority.yaml" when item.Path.StartsWith("sent.", StringComparison.Ordinal) && item.Path.EndsWith(".paths[]", StringComparison.Ordinal):
                result[$"sent:{item.Path["sent.".Length..^".paths[]".Length]} {item.Value}"] = "allowed";
                break;
            case "security.yaml":
                result["secret:" + item.Value] = "declared";
                break;
            case "invariants.yaml":
                var id = item.Value.Split("id:", 2)[1].Trim().Split(',', 2)[0].Trim();
                result["invariant:" + id] = null;
                break;
        }

        return result;
    }
}
