using Custos.Core.Judging;

namespace Custos.Registry.Bugs;

/// <summary>
/// 機械判定で見つけたものを、バグの登録簿に入れる（設計書 第20.7節）。段階1の判定は確定なので、そのまま登録する。
/// 同じ指紋のものは二重に登録しない（登録簿の link に指紋を残す）。
/// 「宣言待ち」（宣言がないことだけが原因の指摘）は登録しない。登録簿は校正の物差しになるので、宣言の不足を不具合として混ぜない（第24.11節）。
/// </summary>
public static class FindingRegistrar
{
    /// <summary>登録する。返り値は（指紋、バグの ID、新規か）。</summary>
    public static IReadOnlyList<(string Fingerprint, string BugId, bool Created)> Register(BugRegistryAdmin registry, IEnumerable<Finding> findings, string finder)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(findings);
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var bug in registry.List())
        {
            foreach (var link in registry.Links(bug.Id).Where(l => l.Kind == "fingerprint"))
            {
                known[link.Reference] = bug.Id;
            }
        }

        var result = new List<(string, string, bool)>();
        foreach (var (finding, count) in Findings.Group(findings.Where(f => f.Stage == 1 && f.Category != "coverage" && !f.IsPendingDeclaration)))
        {
            if (known.TryGetValue(finding.Fingerprint, out var existing))
            {
                result.Add((finding.Fingerprint, existing, false));
                continue;
            }

            var title = finding.Summary.Replace('\n', ' ');
            if (title.Length > 200)
            {
                title = title[..200] + "…";
            }

            var id = registry.Add(new NewBug(
                $"loop:{finder}",
                "loop",
                title,
                Severity: finding.Severity.ToString().ToLowerInvariant(),
                Category: finding.Category,
                Detail: $"判定器 {finding.Judge}、規則 {finding.Rule}、{count} 回検出。{finding.Detail}\n証拠：{string.Join("、", finding.Evidence.Select(e => $"{e.Description}（{e.Path}）"))}",
                Source: "verification_loop"));
            registry.Link(id, "fingerprint", finding.Fingerprint);
            known[finding.Fingerprint] = id;
            result.Add((finding.Fingerprint, id, true));
        }

        return result;
    }
}
