using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Custos.Core.Onboarding;

/// <summary>
/// custos init が書く最小のひな形（設計書 第24.9節、作業指示書 タスク4）。検出した値ごとに、根拠と確かさをコメントに付ける。
/// 確実でない値には「未確認」と書き、custos config check がその数と場所を表示する。
/// </summary>
public static partial class InitWriter
{
    /// <summary>未確認の印（コメントの中の言葉）。</summary>
    public const string UnconfirmedMark = "未確認";

    /// <summary>app.yaml。人間が書くのは名前と重要度だけ（ここでは推定の値を入れ、未確認にする）。</summary>
    public static string AppYaml(string name)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# custos init が作った。人間が確かめて書き換えるのは name と criticality だけ（設計書 第24.8節）。");
        builder.AppendLine("version: 1");
        builder.AppendLine(CultureInfo.InvariantCulture, $"name: {name}          # 推定（package.json の name から）。{UnconfirmedMark}");
        builder.AppendLine("platform: web");
        builder.AppendLine($"criticality: medium     # low / medium / high（個人情報や決済を扱うなら high）。{UnconfirmedMark}");
        builder.AppendLine("required_maturity: 1");
        builder.AppendLine("test_api: none");
        builder.AppendLine("adapter: web-socketio");
        return builder.ToString();
    }

    /// <summary>environment.yaml。pins は FROM のイメージとダイジェスト（取得できたもの）。</summary>
    public static string EnvironmentYaml(PlumbingResult result, IReadOnlyDictionary<string, string> pins)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(pins);
        var builder = new StringBuilder();
        builder.AppendLine("# custos init がアプリのリポジトリから検出した配管（設計書 第24.9節）。値ごとに根拠と確かさを書いた。");
        builder.AppendLine($"# 確実でない値には「{UnconfirmedMark}」と書いてある。確かめたら、その言葉を消す（custos config check が数を表示する）。");
        builder.AppendLine("version: 1");
        Line(builder, 0, "project", result.Get("project"));
        builder.AppendLine("public_endpoint:");
        Line(builder, 2, "host", result.Get("public_endpoint.host"));
        Line(builder, 2, "port", result.Get("public_endpoint.port"));
        builder.AppendLine("app:");
        builder.AppendLine("  build:");
        builder.AppendLine("    context: \"${APP_REPO}\"   # 対象アプリのリポジトリ（読むだけ）");
        Line(builder, 4, "dockerfile", result.Get("app.build.dockerfile"));
        if (pins.Count == 0)
        {
            builder.AppendLine(result.UnpinnedImages.Count == 0
                ? "  image_pins: {}"
                : $"  image_pins: {{}}   # 土台のイメージ（{string.Join("、", result.UnpinnedImages)}）のダイジェストを取得できなかった。{UnconfirmedMark}");
        }
        else
        {
            builder.AppendLine("  image_pins:   # Dockerfile の FROM のイメージを、init がダイジェストで固定した（確実）");
            foreach (var (image, digest) in pins.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                builder.AppendLine(CultureInfo.InvariantCulture, $"    \"{image}\": \"{digest}\"");
            }
        }

        if (result.Environment.Count == 0)
        {
            builder.AppendLine("  environment: {}   # 本番と同じ値だけを書く（検証用の値は足さない）");
        }
        else
        {
            builder.AppendLine("  environment:     # 本番と同じ値だけ（検証用の値は足さない）");
            foreach (var (name, value) in result.Environment.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                Line(builder, 4, name, value);
            }
        }

        if (result.Get("app.command") is { } command)
        {
            Line(builder, 2, "command", command);
        }

        Line(builder, 2, "port", result.Get("app.port"));
        Line(builder, 2, "server_port", result.Get("app.server_port"));
        Line(builder, 2, "data_dir", result.Get("app.data_dir"));
        Line(builder, 2, "db_file", result.Get("app.db_file"));
        Line(builder, 2, "health_path", result.Get("app.health_path"));
        Line(builder, 2, "socketio_path", result.Get("app.socketio_path"));
        if (result.Get("app.user") is { } user)
        {
            Line(builder, 2, "user", user);
        }

        builder.AppendLine("  test_build_dockerfile: environment/testbuild/Dockerfile");
        builder.AppendLine("nodes:");
        builder.AppendLine("  honest_clients: 1");
        builder.AppendLine("  attacker_clients: 1");
        builder.AppendLine("  browsers: 1");
        builder.AppendLine("  sandbox: false   # AI の役を使うときに true にする");
        builder.AppendLine("egress_allow: []   # AI の役を使うときに、モデルの API の宛先を書く（例：api.anthropic.com:443）");
        builder.AppendLine("resource_profiles: {}   # 性能を測るときに書く（設計書 第18.6節）");
        return builder.ToString();
    }

    private static void Line(StringBuilder builder, int indent, string key, DetectedValue? value)
    {
        var pad = new string(' ', indent);
        if (value == null)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"{pad}{key}: ~   # 検出できなかった。{UnconfirmedMark}");
            return;
        }

        var text = Scalar(value.Value);
        var note = $"根拠：{value.Evidence}（{Certainty.Text(value.Certainty)}）";
        if (value.Unconfirmed && !note.Contains(UnconfirmedMark, StringComparison.Ordinal))
        {
            note += "。" + UnconfirmedMark;
        }

        if (value.Candidates.Count > 1)
        {
            note += "。ほかの候補：" + string.Join("、", value.Candidates.Skip(1));
        }

        builder.AppendLine(CultureInfo.InvariantCulture, $"{pad}{key}: {text}   # {note}");
    }

    private static string Scalar(string value)
    {
        if (value.StartsWith('[') || PlainScalar().IsMatch(value))
        {
            return value;
        }

        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    /// <summary>テスト用ビルドで、テスト用APIを有効にするプロセスの名前（起動のコマンドの最後の .js）。</summary>
    public static string ActivationJson(PlumbingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var command = result.Get("app.command")?.Value ?? string.Empty;
        var script = ScriptName().Matches(command).Select(m => m.Value).LastOrDefault() ?? "index.js";
        var pattern = Regex.Escape(script).Replace("\\", "\\\\", StringComparison.Ordinal);
        return "{\n  \"VERIFY_TEST_API\": \"1\",\n  \"VERIFY_TEST_API_PORT\": \"3999\",\n  \"VERIFY_TEST_API_PROCESS_MATCH\": \"" + pattern + "\",\n  \"VERIFY_TEST_API_FAULTS\": \"/opt/verify-faults/faults.js\"\n}\n";
    }

    /// <summary>外部サービスへの依存の候補（drafts/external-deps.md）。</summary>
    public static string ExternalDepsMarkdown(PlumbingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var builder = new StringBuilder();
        builder.AppendLine("# 外部サービスへの依存の候補（custos init）");
        builder.AppendLine();
        builder.AppendLine("検証環境は閉じたネットワークで動くので、外部サービスには届きません（設計書 第12.6節、第13.6節）。");
        builder.AppendLine("それぞれについて、代役が要るか（届かないとアプリが動かないか）を決めてください。代役は自動では作りません（設計書 第24.9節）。");
        builder.AppendLine();
        if (result.External.Count == 0)
        {
            builder.AppendLine("見つかりませんでした（環境変数の名前と、決済・メール・クラウドの SDK を探しました）。");
            return builder.ToString();
        }

        builder.AppendLine("| 名前 | 種類 | 根拠 | 代役が要るか |");
        builder.AppendLine("|---|---|---|---|");
        foreach (var dep in result.External)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"| `{dep.Name}` | {dep.Kind} | {dep.Evidence} | 未確認 |");
        }

        return builder.ToString();
    }

    /// <summary>config/ の中の「未確認」の印の場所（ファイルと行）。</summary>
    public static IReadOnlyList<(string File, int Line, string Text)> Unconfirmed(string configDir)
    {
        var found = new List<(string, int, string)>();
        if (!Directory.Exists(configDir))
        {
            return found;
        }

        foreach (var file in Directory.GetFiles(configDir, "*.yaml").Order(StringComparer.Ordinal))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var hash = lines[i].IndexOf('#', StringComparison.Ordinal);
                if (hash >= 0 && lines[i][hash..].Contains(UnconfirmedMark, StringComparison.Ordinal) && i >= 2)
                {
                    found.Add((Path.GetFileName(file), i + 1, lines[i].Trim()));
                }
            }
        }

        return found;
    }

    /// <summary>environment.yaml の、ある値の行を書き換える（候補を試すとき）。key は app.port のような経路。</summary>
    public static string Replace(string yaml, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(key);
        var parts = key.Split('.');
        var lines = yaml.Split('\n').ToList();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < lines.Count && depth < parts.Length; i++)
        {
            var pad = new string(' ', depth * 2);
            if (i < start || !lines[i].StartsWith(pad + parts[depth] + ":", StringComparison.Ordinal))
            {
                continue;
            }

            if (depth == parts.Length - 1)
            {
                var comment = lines[i].IndexOf("   #", StringComparison.Ordinal);
                lines[i] = $"{pad}{parts[depth]}: {Scalar(value)}" + (comment >= 0 ? lines[i][comment..] : string.Empty);
                return string.Join('\n', lines);
            }

            depth++;
            start = i + 1;
        }

        throw new Util.CustosException($"environment.yaml に {key} がありません");
    }

    [GeneratedRegex("^[A-Za-z0-9_./-]+$")]
    private static partial Regex PlainScalar();

    [GeneratedRegex("[A-Za-z0-9_./-]+\\.(?:c|m)?js")]
    private static partial Regex ScriptName();
}
