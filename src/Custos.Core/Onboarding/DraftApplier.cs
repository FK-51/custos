using System.Globalization;
using System.Text.Json.Nodes;
using Custos.Core.Config;
using Custos.Core.Util;

namespace Custos.Core.Onboarding;

/// <summary>承認の記録（&lt;verify-repo&gt;/approvals.jsonl。追記だけ）。</summary>
public sealed record Approval(string Item, string Fact, string Direction, string Reason, string By, DateTimeOffset At);

/// <summary>
/// 下書きの取り込み（custos draft accept。設計書 第24.13節、作業指示書 タスク8）。選んだ項目を config/ と scenarios/ のファイルに書き足す。
/// 人間が書いたコメントと並び順を残すため、YAML を書き直さず、文字を挿入する。書き足した後に読み直し、
/// 意味の上で増えたものが、選んだ項目とちょうど同じであることを確かめる。違えば元に戻して止める。コミットはしない（人間が行う）。
/// </summary>
public static class DraftApplier
{
    /// <summary>取り込む。返り値は書き足したファイル（検証用リポジトリからの相対）。</summary>
    public static IReadOnlyList<string> Apply(string verifyRepo, IReadOnlyList<DraftItem> items, string? generatedDir)
    {
        ArgumentNullException.ThrowIfNull(verifyRepo);
        ArgumentNullException.ThrowIfNull(items);
        var configDir = Path.Combine(verifyRepo, "config");
        var before = ConfigLoader.Load(configDir, generatedDir).Require();
        var beforeFacts = ConfigFacts.From(before);

        // 元に戻すための写し
        var backups = new Dictionary<string, string?>(StringComparer.Ordinal);
        string Target(string relative)
        {
            var path = Path.Combine(verifyRepo, relative);
            if (!backups.ContainsKey(path))
            {
                backups[path] = File.Exists(path) ? File.ReadAllText(path) : null;
            }

            return path;
        }

        var touched = new List<string>();
        try
        {
            foreach (var item in items)
            {
                if (item.Status == DraftStatus.Decide || item.Value == "?")
                {
                    throw new CustosException($"{item.Id} は人間が決める項目です（取り込めません。宣言を自分で書いてください）：{item.Summary}");
                }

                if (item.File.StartsWith("scenarios/", StringComparison.Ordinal))
                {
                    var destination = Target(item.File);
                    if (File.Exists(destination))
                    {
                        throw new CustosException($"{item.File} は既にあります（上書きしません）");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? verifyRepo);
                    File.Copy(Path.Combine(verifyRepo, item.Value), destination);
                    touched.Add(item.File);
                    continue;
                }

                var relative = Path.Combine("config", item.File);
                var path = Target(relative);
                var text = File.Exists(path) ? File.ReadAllText(path) : Initial(item.File, generatedDir);
                text = Insert(text, item);
                File.WriteAllText(path, text);
                if (!touched.Contains(relative))
                {
                    touched.Add(relative);
                }
            }

            // 読み直して、意味の上で増えたものが、選んだ項目とちょうど同じかを確かめる
            var loaded = ConfigLoader.Load(configDir, generatedDir);
            if (!loaded.Ok)
            {
                throw new CustosException("取り込んだ後の設定に誤りがあります：" + string.Join("; ", loaded.FormatErrors.Concat(loaded.ReferenceErrors).Select(e => e.ToString()).Take(5)));
            }

            var afterFacts = ConfigFacts.From(loaded.Require());
            var expected = items.SelectMany(i => ConfigFacts.Expected(i)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            var changes = ConfigFacts.Diff(beforeFacts, afterFacts);
            var prefixes = items.SelectMany(ConfigFacts.ExpectedPrefixes).ToList();
            var allowed = items.SelectMany(ConfigFacts.AllowedPrefixes).ToList();
            var unexpected = changes.Where(c => !prefixes.Concat(allowed).Any(p => c.Fact == p || c.Fact.StartsWith(p, StringComparison.Ordinal)) && (!expected.TryGetValue(c.Fact, out var value) || (value != null && value != c.New))).ToList();
            var missing = expected.Keys.Where(f => !afterFacts.ContainsKey(f) || (expected[f] is { } v && afterFacts[f] != v)).ToList();
            missing.AddRange(prefixes.Where(p => !changes.Any(c => c.Fact.StartsWith(p, StringComparison.Ordinal)) && !p.StartsWith("environment:", StringComparison.Ordinal)));
            if (unexpected.Count > 0 || missing.Count > 0)
            {
                throw new CustosException("書き足した結果が、選んだ項目と一致しません（書いていません）。"
                    + (unexpected.Count > 0 ? " 予期しない変化：" + string.Join("、", unexpected.Select(c => $"{c.Fact}（{c.Old ?? "なし"} → {c.New ?? "なし"}）")) : string.Empty)
                    + (missing.Count > 0 ? " 増えなかったもの：" + string.Join("、", missing) : string.Empty));
            }

            return touched;
        }
        catch
        {
            foreach (var (path, content) in backups)
            {
                if (content == null)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                else
                {
                    File.WriteAllText(path, content);
                }
            }

            throw;
        }
    }

    /// <summary>ファイルがないときの中身。state.yaml は、フレームワークが作ったもの（generated）があれば、それから始める（取り込まなかったキーが消えないように）。</summary>
    private static string Initial(string file, string? generatedDir) => file switch
    {
        "state.yaml" when generatedDir != null && File.Exists(Path.Combine(generatedDir, "state.yaml")) =>
            "# custos draft accept が、DB のスキーマから作った状態キー（<data>/generated/state.yaml）から始めて作った\n" + File.ReadAllText(Path.Combine(generatedDir, "state.yaml")),
        "state.yaml" => "version: 1\nstate:\n",
        "authority.yaml" => "# custos draft accept が作った（設計書 第18.3節）\nversion: 1\nactors: [owner, member, outsider, anonymous]\n",
        "security.yaml" => "# custos draft accept が作った（設計書 第18.5節）。goals は人間が決める\nversion: 1\ngoals: []\n",
        "invariants.yaml" => "# custos draft accept が作った（設計書 第18.4節）\nversion: 1\ninvariants: []\n",
        _ => "version: 1\n",
    };

    /// <summary>1項目を書き足す（文字の挿入）。</summary>
    public static string Insert(string text, DraftItem item)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(item);
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n').ToList();
        var comment = $"# custos draft accept {item.Id}（{(item.Basis.Count > 0 ? item.Basis[0] : "?")}、{Certainty.Text(item.Certainty)}）";
        switch (item.File, Kind(item.Path))
        {
            case ("state.yaml", "state"):
                AddMapEntry(lines, "state", Key(item.Path["state.".Length..]), item.Value, comment);
                break;
            case ("environment.yaml", _):
                return InitWriter.Replace(text, item.Path, item.Value);
            case ("authority.yaml", "phases"):
                AddMapEntry(lines, "phases", Key(item.Path["phases.".Length..]), item.Value, comment);
                break;
            case ("authority.yaml", "visibility"):
                SetVisibility(lines, item.Path["state.".Length..^".visibility".Length], item.Value, comment);
                break;
            case ("authority.yaml", "inputs"):
                AddMapEntry(lines, "inputs", DraftBuilder.Quote(item.Path["inputs.".Length..]), item.Value, comment);
                break;
            case ("authority.yaml", "sent"):
                AddSentPath(lines, item.Path["sent.".Length..^".paths[]".Length], item.Value, comment);
                break;
            case ("security.yaml", _):
                AddStateKeySecret(lines, item.Value, comment);
                break;
            case ("invariants.yaml", _):
                AddListItem(lines, "invariants", item.Value, comment);
                break;
            default:
                throw new CustosException($"取り込み方の決まっていない項目です：{item.File} {item.Path}");
        }

        return string.Join('\n', lines) + "\n";
    }

    private static string Kind(string path) => path.EndsWith(".visibility", StringComparison.Ordinal) ? "visibility" : path.Split('.')[0];

    private static string Key(string key) => key.Contains(' ', StringComparison.Ordinal) || key.Contains(':', StringComparison.Ordinal) ? DraftBuilder.Quote(key) : key;

    /// <summary>最上位のキーの行（なければ -1）。</summary>
    private static int TopLevel(List<string> lines, string key) => lines.FindIndex(l => l.StartsWith(key + ":", StringComparison.Ordinal));

    /// <summary>最上位のキーの塊の終わり（次の最上位のキーの手前。末尾の空行とコメントは含めない）。</summary>
    private static int BlockEnd(List<string> lines, int start)
    {
        var end = start + 1;
        var last = start;
        while (end < lines.Count && (lines[end].Length == 0 || lines[end].StartsWith(' ') || lines[end].StartsWith('#')))
        {
            if (lines[end].StartsWith(' '))
            {
                last = end;
            }

            end++;
        }

        return last + 1;
    }

    /// <summary>最上位のキーの塊（マップ）を用意する（なければ足す。空の {} はブロックにする）。返り値はキーの行。</summary>
    private static int EnsureBlock(List<string> lines, string key)
    {
        var index = TopLevel(lines, key);
        if (index < 0)
        {
            lines.Add(key + ":");
            return lines.Count - 1;
        }

        var rest = lines[index][(key.Length + 1)..].Trim();
        var restNoComment = rest.Split('#')[0].Trim();
        if (restNoComment is "{}" or "[]")
        {
            lines[index] = key + ":" + (rest.Contains('#', StringComparison.Ordinal) ? "   " + rest[rest.IndexOf('#', StringComparison.Ordinal)..] : string.Empty);
        }
        else if (restNoComment.Length > 0)
        {
            throw new CustosException($"{key} がフロー形式（1行）で書かれているので、書き足せません。ブロック形式に直してから取り込んでください");
        }

        return index;
    }

    private static void AddMapEntry(List<string> lines, string top, string key, string value, string comment)
    {
        var index = EnsureBlock(lines, top);
        var end = BlockEnd(lines, index);
        lines.Insert(end, $"  {key}: {value}   {comment}");
    }

    private static void AddListItem(List<string> lines, string top, string value, string comment)
    {
        var index = EnsureBlock(lines, top);
        var end = BlockEnd(lines, index);
        lines.Insert(end, $"  - {value}   {comment}");
    }

    /// <summary>authority.yaml の state.&lt;key&gt;.visibility を書く（項目がフロー形式ならその中に、ブロック形式なら行を足す、なければ項目を足す）。</summary>
    private static void SetVisibility(List<string> lines, string key, string value, string comment)
    {
        var index = EnsureBlock(lines, "state");
        var end = BlockEnd(lines, index);
        for (var i = index + 1; i < end; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("  " + key + ":", StringComparison.Ordinal) && !line.StartsWith("  " + DraftBuilder.Quote(key) + ":", StringComparison.Ordinal))
            {
                continue;
            }

            var open = line.IndexOf('{', StringComparison.Ordinal);
            var close = line.LastIndexOf('}');
            if (open >= 0 && close > open)
            {
                var inner = line[(open + 1)..close];
                var parts = inner.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0 && !p.StartsWith("visibility:", StringComparison.Ordinal)).ToList();
                parts.Add("visibility: " + value);
                lines[i] = line[..(open + 1)] + " " + string.Join(", ", parts) + " " + line[close..] + (line[(close + 1)..].Contains('#', StringComparison.Ordinal) ? string.Empty : "   " + comment);
                return;
            }

            // ブロック形式：その下の visibility の行を置き換えるか、足す
            var j = i + 1;
            while (j < end && lines[j].StartsWith("    ", StringComparison.Ordinal))
            {
                if (lines[j].TrimStart().StartsWith("visibility:", StringComparison.Ordinal))
                {
                    lines[j] = "    visibility: " + value + "   " + comment;
                    return;
                }

                j++;
            }

            lines.Insert(i + 1, "    visibility: " + value + "   " + comment);
            return;
        }

        lines.Insert(end, $"  {Key(key)}: {{ visibility: {value} }}   {comment}");
    }

    /// <summary>authority.yaml の sent.&lt;event&gt;.paths に路を足す。</summary>
    private static void AddSentPath(List<string> lines, string eventName, string path, string comment)
    {
        var index = EnsureBlock(lines, "sent");
        var end = BlockEnd(lines, index);
        var quoted = DraftBuilder.Quote(path);
        for (var i = index + 1; i < end; i++)
        {
            if (!lines[i].StartsWith("  " + eventName + ":", StringComparison.Ordinal))
            {
                continue;
            }

            // 「  event: { paths: [...] }」か、次の行の「    paths: [...]」
            for (var j = i; j < Math.Min(end, i + 3); j++)
            {
                var open = lines[j].IndexOf("paths:", StringComparison.Ordinal);
                var bracket = open >= 0 ? lines[j].IndexOf('[', open) : -1;
                var closing = bracket >= 0 ? lines[j].IndexOf(']', bracket) : -1;
                if (closing > bracket && bracket >= 0)
                {
                    var inner = lines[j][(bracket + 1)..closing].Trim();
                    lines[j] = lines[j][..(bracket + 1)] + (inner.Length == 0 ? quoted : inner + ", " + quoted) + lines[j][closing..];
                    return;
                }
            }

            throw new CustosException($"sent.{eventName} の paths を見つけられません（paths: [...] の形で書いてください）");
        }

        lines.Insert(end, $"  {eventName}:   {comment}");
        lines.Insert(end + 1, $"    paths: [{quoted}]");
    }

    /// <summary>security.yaml の flags.state_keys に状態キーを足す。</summary>
    private static void AddStateKeySecret(List<string> lines, string key, string comment)
    {
        var flags = TopLevel(lines, "flags");
        if (flags < 0)
        {
            lines.Add("flags:");
            lines.Add($"  state_keys: [{key}]   {comment}");
            return;
        }

        var end = BlockEnd(lines, flags);
        for (var i = flags + 1; i < end; i++)
        {
            var open = lines[i].IndexOf("state_keys:", StringComparison.Ordinal);
            if (open < 0)
            {
                continue;
            }

            var bracket = lines[i].IndexOf('[', open);
            var closing = bracket >= 0 ? lines[i].IndexOf(']', bracket) : -1;
            if (closing > bracket && bracket >= 0)
            {
                var inner = lines[i][(bracket + 1)..closing].Trim();
                lines[i] = lines[i][..(bracket + 1)] + (inner.Length == 0 ? key : inner + ", " + key) + lines[i][closing..];
                return;
            }

            throw new CustosException("flags.state_keys を [..] の形で書いてください");
        }

        lines.Insert(end, $"  state_keys: [{key}]   {comment}");
    }

    /// <summary>承認の記録を追記する。</summary>
    public static void Record(string verifyRepo, IEnumerable<Approval> approvals)
    {
        ArgumentNullException.ThrowIfNull(approvals);
        var path = Path.Combine(verifyRepo, "approvals.jsonl");
        foreach (var approval in approvals)
        {
            File.AppendAllText(path, new JsonObject
            {
                ["item"] = approval.Item,
                ["fact"] = approval.Fact,
                ["direction"] = approval.Direction,
                ["reason"] = approval.Reason,
                ["by"] = approval.By,
                ["at"] = approval.At.ToString("O", CultureInfo.InvariantCulture),
            }.ToJsonString() + "\n");
        }
    }

    /// <summary>承認の記録を読む。</summary>
    public static IReadOnlyList<Approval> Approvals(string verifyRepo)
    {
        var path = Path.Combine(verifyRepo, "approvals.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        return File.ReadAllLines(path).Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)).OfType<JsonObject>()
            .Select(o => new Approval(o["item"]?.ToString() ?? string.Empty, o["fact"]?.ToString() ?? string.Empty, o["direction"]?.ToString() ?? string.Empty, o["reason"]?.ToString() ?? string.Empty, o["by"]?.ToString() ?? string.Empty,
                DateTimeOffset.TryParse(o["at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue)).ToList();
    }
}
