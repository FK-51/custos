using System.Globalization;
using System.Reflection;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace Custos.Core.Config;

/// <summary>
/// 設定ファイルの、実際に使われる値と出どころ（設計書 第24.12節）。
/// Origin は default（ファイルがなく既定値だけ）、file（既定値のないファイル）、merged（既定値にファイルを重ねた）、generated（フレームワークが作った）。
/// Provenance は値の経路（例：categories.core_flow.error_upper）ごとの出どころ（「既定値」かファイル名）。
/// </summary>
public sealed record EffectiveFile(string Name, string Origin, YamlNode Root, IReadOnlyDictionary<string, string> Provenance);

/// <summary>
/// アプリに依らない設定の既定値（設計書 第24.12節）。sampling.yaml、performance.yaml、agents.yaml、rules/replay.yaml は
/// フレームワークが既定値を持ち、検証用リポジトリにファイルがなければ既定値を使う。ファイルがあれば、書いた項目だけが既定値を上書きする。
/// 重ね方（docs/configuration-defaults.md）：
/// - マップは項目ごとに重ねる（ファイルにない項目は既定値のまま）。
/// - リストは丸ごと置き換える。
/// - 決まった位置のマップは丸ごと置き換える（agents.yaml の roles の各役割、sampling.yaml の categories の各種類）。
///   一部だけ重ねると、エージェントを変えた役割に別のエージェントのモデル名が残るなど、意図しない組み合わせになるため。
/// </summary>
public static class ConfigDefaults
{
    /// <summary>既定値の出どころの名前。</summary>
    public const string DefaultSource = "既定値";

    /// <summary>既定値を持つ config/ のファイル。</summary>
    public static readonly IReadOnlyList<string> ConfigFiles = ["sampling.yaml", "performance.yaml", "agents.yaml"];

    /// <summary>丸ごと置き換える位置（ファイルごと。* は任意のキー）。</summary>
    private static readonly Dictionary<string, string[]> AtomicPaths = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["agents.yaml"] = ["roles.*"],
        ["sampling.yaml"] = ["categories.*"],
    };

    /// <summary>既定値の文字列（埋め込みのリソース）。name は sampling.yaml、performance.yaml、agents.yaml、replay.yaml。</summary>
    public static string Text(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var assembly = typeof(ConfigDefaults).Assembly;
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".Defaults." + name, StringComparison.Ordinal))
            ?? throw new ArgumentException("既定値のないファイルです：" + name, nameof(name));
        using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException("既定値を読めません：" + name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>既定値を持つファイルか（config/ の中の名前、または replay.yaml）。</summary>
    public static bool HasDefault(string name) => ConfigFiles.Contains(name, StringComparer.Ordinal) || name == "replay.yaml";

    /// <summary>
    /// 既定値にファイルを重ねる。fileRoot が null なら既定値だけ。返り値は重ねた結果と、値ごとの出どころ。
    /// </summary>
    public static (YamlNode Root, IReadOnlyDictionary<string, string> Provenance) Merge(string name, YamlNode defaultRoot, YamlNode? fileRoot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(defaultRoot);
        var provenance = new Dictionary<string, string>(StringComparer.Ordinal);
        var atomic = AtomicPaths.TryGetValue(name, out var paths) ? paths : [];
        var root = MergeNode(defaultRoot, fileRoot, string.Empty, name, atomic, provenance);
        return (root, provenance);
    }

    private static YamlNode MergeNode(YamlNode defaultNode, YamlNode? fileNode, string path, string fileName, string[] atomic, Dictionary<string, string> provenance)
    {
        if (fileNode == null)
        {
            Mark(defaultNode, path, DefaultSource, provenance);
            return defaultNode;
        }

        if (defaultNode is not YamlMappingNode defaultMap || fileNode is not YamlMappingNode fileMap || IsAtomic(path, atomic))
        {
            Mark(fileNode, path, fileName, provenance);
            return fileNode;
        }

        var merged = new YamlMappingNode();
        var fileEntries = fileMap.Children.Where(c => c.Key is YamlScalarNode).ToDictionary(c => ((YamlScalarNode)c.Key).Value ?? string.Empty, c => c.Value, StringComparer.Ordinal);
        foreach (var (key, value) in defaultMap.Children)
        {
            var name = (key as YamlScalarNode)?.Value ?? string.Empty;
            var child = Join(path, name);
            fileEntries.TryGetValue(name, out var fromFile);
            merged.Add(fromFile != null ? fileMap.Children.First(c => (c.Key as YamlScalarNode)?.Value == name).Key : key, MergeNode(value, fromFile, child, fileName, atomic, provenance));
        }

        foreach (var (key, value) in fileMap.Children)
        {
            var name = (key as YamlScalarNode)?.Value ?? string.Empty;
            if (defaultMap.Children.Keys.OfType<YamlScalarNode>().Any(k => k.Value == name))
            {
                continue;
            }

            Mark(value, Join(path, name), fileName, provenance);
            merged.Add(key, value);
        }

        return merged;
    }

    private static bool IsAtomic(string path, string[] atomic)
    {
        foreach (var pattern in atomic)
        {
            var a = pattern.Split('.');
            var b = path.Split('.');
            if (a.Length == b.Length && a.Zip(b).All(p => p.First == "*" || p.First == p.Second))
            {
                return true;
            }
        }

        return false;
    }

    private static string Join(string path, string key) => path.Length == 0 ? key : path + "." + key;

    /// <summary>そのノードの下の値（葉。リストは丸ごと）に出どころを付ける。</summary>
    private static void Mark(YamlNode node, string path, string source, Dictionary<string, string> provenance)
    {
        if (node is YamlMappingNode map && map.Children.Count > 0)
        {
            foreach (var (key, value) in map.Children)
            {
                Mark(value, Join(path, (key as YamlScalarNode)?.Value ?? string.Empty), source, provenance);
            }

            return;
        }

        provenance[path] = source;
    }

    /// <summary>
    /// 実際に使われる値を、出どころの注記つきの YAML にする（custos config show --effective）。
    /// 値の書き方は読み直せる形にするが、コメントと並びは元のファイルのままではない。
    /// </summary>
    public static string Render(EffectiveFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"# {file.Name}（{OriginText(file.Origin)}）");
        RenderNode(file.Root, string.Empty, 0, file.Provenance, builder);
        return builder.ToString();
    }

    /// <summary>出どころの種類の説明。</summary>
    public static string OriginText(string origin) => origin switch
    {
        "default" => "ファイルがないので、すべて既定値",
        "merged" => "既定値にファイルを重ねたもの",
        "generated" => "フレームワークが作ったもの",
        "file" => "ファイルのまま",
        _ => origin,
    };

    private static void RenderNode(YamlNode node, string path, int indent, IReadOnlyDictionary<string, string> provenance, StringBuilder builder)
    {
        if (node is not YamlMappingNode map)
        {
            return;
        }

        var pad = new string(' ', indent);
        foreach (var (key, value) in map.Children)
        {
            var name = (key as YamlScalarNode)?.Value ?? string.Empty;
            var child = Join(path, name);
            if (value is YamlMappingNode childMap && childMap.Children.Count > 0)
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"{pad}{name}:");
                RenderNode(value, child, indent + 2, provenance, builder);
                continue;
            }

            var source = provenance.TryGetValue(child, out var s) ? s : "?";
            builder.AppendLine(CultureInfo.InvariantCulture, $"{pad}{name}: {Flow(value)}  # {source}");
        }
    }

    /// <summary>値を1行の YAML にする（フロー形式）。</summary>
    public static string Flow(YamlNode node) => node switch
    {
        YamlScalarNode scalar => Scalar(scalar),
        YamlSequenceNode sequence => "[" + string.Join(", ", sequence.Children.Select(Flow)) + "]",
        YamlMappingNode map => "{ " + string.Join(", ", map.Children.Select(c => $"{Flow(c.Key)}: {Flow(c.Value)}")) + " }",
        _ => "~",
    };

    private static string Scalar(YamlScalarNode scalar)
    {
        var value = scalar.Value ?? string.Empty;
        if (scalar.Style is YamlDotNet.Core.ScalarStyle.SingleQuoted or YamlDotNet.Core.ScalarStyle.DoubleQuoted
            || value.Length == 0 || value.IndexOfAny([':', '#', '{', '}', '[', ']', ',', '"', '\'', '\n']) >= 0 || value != value.Trim())
        {
            return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
        }

        return value;
    }

    /// <summary>
    /// rules/replay.yaml（再生の規則）を、既定値に重ねて読む。読めなければ例外。log_sql と apply は既定値にないので、
    /// ファイルに書いていなければ、その項目のない JSON になる。
    /// </summary>
    public static (YamlNode Root, string Origin, string Hash) LoadReplayRules(string verifyRepo)
    {
        ArgumentNullException.ThrowIfNull(verifyRepo);
        var defaultText = Text("replay.yaml");
        var defaultRoot = Load(defaultText, "replay.yaml（既定値）");
        var path = Path.Combine(verifyRepo, "rules", "replay.yaml");
        if (!System.IO.File.Exists(path))
        {
            return (defaultRoot, "default", Util.Hashing.Sha256Hex(defaultText));
        }

        var text = System.IO.File.ReadAllText(path);
        var (root, _) = Merge("replay.yaml", defaultRoot, Load(text, "rules/replay.yaml"));
        return (root, "merged", Util.Hashing.Sha256Hex(defaultText + "\n" + text));
    }

    /// <summary>YAML の文字列を、最上位のノードとして読む。読めなければ例外。</summary>
    public static YamlNode Load(string text, string file)
    {
        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(text);
            stream.Load(reader);
            return stream.Documents.Count > 0 ? stream.Documents[0].RootNode : new YamlMappingNode();
        }
        catch (YamlDotNet.Core.YamlException e)
        {
            throw new Util.CustosException($"{file} を読めません：{e.Message}");
        }
    }
}
