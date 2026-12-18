using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Custos.Core.Onboarding;

/// <summary>確かさ（設計書 第24.9節）。</summary>
public static class Certainty
{
    /// <summary>確実（ファイルにそのまま書いてある）。</summary>
    public const string Certain = "certain";

    /// <summary>推定（複数の手がかりから選んだ、または既定値）。</summary>
    public const string Estimated = "estimated";

    /// <summary>AI による推定。</summary>
    public const string Ai = "ai";

    /// <summary>表示の言葉。</summary>
    public static string Text(string certainty) => certainty switch
    {
        Certain => "確実",
        Ai => "AIによる推定",
        _ => "推定",
    };
}

/// <summary>
/// 検出した値。Evidence は根拠（ファイルと行）。Candidates は、適合テストに通らなかったときに順に試す値（最初が Value）。
/// 確実でない値は、人間が確認するまで「未確認」と表示する。
/// </summary>
public sealed record DetectedValue(string Key, string Value, string Certainty, string Evidence, IReadOnlyList<string> Candidates)
{
    /// <summary>未確認か（確実でない）。</summary>
    public bool Unconfirmed => Certainty != Onboarding.Certainty.Certain;
}

/// <summary>外部サービスへの依存の候補（代役の要否を人間が決める。代役は自動では作らない）。</summary>
public sealed record ExternalDependency(string Name, string Kind, string Evidence);

/// <summary>配管の検出の結果。</summary>
public sealed record PlumbingResult(
    IReadOnlyDictionary<string, DetectedValue> Values,
    IReadOnlyDictionary<string, DetectedValue> Environment,
    IReadOnlyList<string> UnpinnedImages,
    IReadOnlyList<ExternalDependency> External,
    IReadOnlyList<string> Notes)
{
    /// <summary>値を引く。</summary>
    public DetectedValue? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
}

/// <summary>
/// 配管の自動検出（設計書 第24.9節、作業指示書 タスク4）。アプリのリポジトリを読むだけで、変えない。
/// 読むもの：Dockerfile、compose のファイル、package.json とワークスペースの設定（turbo.json）、ORM のスキーマ（Prisma）、サーバーのコード。
/// 完全な構文解析はしない。読めなかった値は「未確認」にする。
/// </summary>
public static partial class PlumbingDetector
{
    private static readonly string[] SkipDirs = ["node_modules", ".git", ".next", "dist", "build", ".turbo", "coverage", "vendor"];

    private static readonly string[] CodeExtensions = [".js", ".cjs", ".mjs", ".ts", ".tsx", ".jsx"];

    /// <summary>外部サービスの SDK とみなすパッケージ（名前の先頭で照合）。</summary>
    private static readonly (string Prefix, string Kind)[] SdkPackages =
    [
        ("stripe", "決済"), ("@stripe/", "決済"), ("paypal", "決済"), ("@paypal/", "決済"),
        ("nodemailer", "メール"), ("@sendgrid/", "メール"), ("mailgun", "メール"), ("postmark", "メール"), ("resend", "メール"),
        ("aws-sdk", "クラウド"), ("@aws-sdk/", "クラウド"), ("@google-cloud/", "クラウド"), ("firebase", "クラウド"), ("firebase-admin", "クラウド"), ("@azure/", "クラウド"),
        ("twilio", "通知"), ("@slack/", "通知"), ("web-push", "通知"),
        ("@sentry/", "監視"), ("newrelic", "監視"), ("dd-trace", "監視"),
        ("redis", "外部のデータベース"), ("ioredis", "外部のデータベース"), ("pg", "外部のデータベース"), ("mysql", "外部のデータベース"), ("mysql2", "外部のデータベース"), ("mongodb", "外部のデータベース"), ("mongoose", "外部のデータベース"),
        ("openai", "AI の API"), ("@anthropic-ai/", "AI の API"), ("@google/generative-ai", "AI の API"),
        ("passport-google", "外部の認証"), ("passport-github", "外部の認証"), ("next-auth", "外部の認証"), ("@auth0/", "外部の認証"),
    ];

    /// <summary>検出する。</summary>
    public static PlumbingResult Detect(string appRepo)
    {
        ArgumentNullException.ThrowIfNull(appRepo);
        var values = new Dictionary<string, DetectedValue>(StringComparer.Ordinal);
        var env = new Dictionary<string, DetectedValue>(StringComparer.Ordinal);
        var notes = new List<string>();
        var external = new List<ExternalDependency>();
        void Set(string key, string value, string certainty, string evidence, params string[] candidates)
        {
            var all = new List<string> { value };
            all.AddRange(candidates.Where(c => c != value).Distinct(StringComparer.Ordinal));
            values[key] = new DetectedValue(key, value, certainty, evidence, all);
        }

        // package.json（ルート）
        var package = ReadJson(Path.Combine(appRepo, "package.json"));
        var packageName = package?["name"]?.ToString();
        var project = ProjectName(packageName ?? Path.GetFileName(Path.GetFullPath(appRepo)));
        Set("project", project, Certainty.Estimated, packageName != null ? "package.json の name" : "リポジトリのディレクトリの名前");
        var workspaces = Workspaces(appRepo, package);
        if (File.Exists(Path.Combine(appRepo, "turbo.json")))
        {
            notes.Add($"turbo.json があります：1つのコンテナで、ワークスペース（{string.Join("、", workspaces.Select(w => Path.GetRelativePath(appRepo, w)))}）の複数のプロセスが起動する構成です（画面とゲームサーバーが別のポートのことがあります）");
        }

        var packages = new[] { appRepo }.Concat(workspaces).Select(dir => (Dir: dir, Json: ReadJson(Path.Combine(dir, "package.json")))).Where(p => p.Json != null).ToList();
        foreach (var (dir, json) in packages)
        {
            foreach (var section in new[] { "dependencies", "devDependencies" })
            {
                if (json?[section] is not JsonObject deps)
                {
                    continue;
                }

                foreach (var (name, version) in deps)
                {
                    if (name is "socket.io" && section == "dependencies" && !values.ContainsKey("socketio.version"))
                    {
                        Set("socketio.version", version?.ToString() ?? "?", Certainty.Certain, $"{Rel(appRepo, Path.Combine(dir, "package.json"))} の dependencies");
                    }

                    if (section == "dependencies" && SdkPackages.FirstOrDefault(s => s.Prefix.EndsWith('/') ? name.StartsWith(s.Prefix, StringComparison.Ordinal) : name == s.Prefix) is { Prefix: not null } sdk)
                    {
                        external.Add(new ExternalDependency(name, sdk.Kind, $"{Rel(appRepo, Path.Combine(dir, "package.json"))} の dependencies"));
                    }
                }
            }
        }

        // Dockerfile
        var dockerfile = Path.Combine(appRepo, "Dockerfile");
        var docker = File.Exists(dockerfile) ? ParseDockerfile(File.ReadAllLines(dockerfile)) : null;
        if (docker != null)
        {
            Set("app.build.dockerfile", "Dockerfile", Certainty.Certain, "リポジトリの直下の Dockerfile");
        }
        else
        {
            Set("app.build.dockerfile", "Dockerfile", Certainty.Estimated, "Dockerfile が見つかりません（未確認）");
            notes.Add("リポジトリの直下に Dockerfile がありません。アプリのイメージの作り方を確かめてください");
        }

        // compose（本番に近いもの：ports と healthcheck のある service）
        var compose = FindCompose(appRepo);

        // 起動のコマンド
        if (compose?.Command is { } composeCommand)
        {
            Set("app.command", composeCommand.Value, Certainty.Certain, compose.File + ":" + composeCommand.Line.ToString(CultureInfo.InvariantCulture));
        }
        else if (docker?.Cmd is { } cmd)
        {
            Set("app.command", cmd.Value, Certainty.Certain, "Dockerfile:" + cmd.Line.ToString(CultureInfo.InvariantCulture));
        }

        // 実行する利用者
        if (docker?.User is { } user)
        {
            Set("app.user", user.Value, Certainty.Certain, "Dockerfile:" + user.Line.ToString(CultureInfo.InvariantCulture));
        }

        // 環境変数（本番と同じ値だけ。検証用の値は足さない）
        if (compose != null)
        {
            foreach (var (name, value) in compose.Environment)
            {
                env[name] = new DetectedValue("app.environment." + name, value.Value, Certainty.Certain, compose.File + ":" + value.Line.ToString(CultureInfo.InvariantCulture), [value.Value]);
            }
        }

        // ポート
        var exposed = docker?.Expose ?? [];
        Located<string>? envPort = docker != null && docker.Env.TryGetValue("PORT", out var p) ? p : null;
        var serverPortFromCode = ListenPort(appRepo, workspaces);
        if (compose?.ContainerPort is { } mapped)
        {
            Set("app.port", mapped.Value.ToString(CultureInfo.InvariantCulture), Certainty.Certain, $"{compose.File}:{mapped.Line} の ports", [.. exposed.Select(e => e.Value.ToString(CultureInfo.InvariantCulture))]);
            if (compose.HostPort is { } host)
            {
                Set("public_endpoint.port", host.Value.ToString(CultureInfo.InvariantCulture), Certainty.Estimated, $"{compose.File}:{host.Line} の ports（本番の公開ポート）");
            }
        }
        else if (exposed.Count > 0)
        {
            var first = exposed[0];
            Set("app.port", first.Value.ToString(CultureInfo.InvariantCulture), exposed.Count == 1 ? Certainty.Certain : Certainty.Estimated, "Dockerfile:" + first.Line.ToString(CultureInfo.InvariantCulture) + " の EXPOSE", [.. exposed.Skip(1).Select(e => e.Value.ToString(CultureInfo.InvariantCulture))]);
        }
        else if (envPort is { } portEnv)
        {
            Set("app.port", portEnv.Value, Certainty.Estimated, "Dockerfile:" + portEnv.Line.ToString(CultureInfo.InvariantCulture) + " の ENV PORT");
        }
        else if (serverPortFromCode != null)
        {
            Set("app.port", serverPortFromCode.Value.Value, Certainty.Estimated, serverPortFromCode.Value.Evidence);
        }
        else
        {
            Set("app.port", "3000", Certainty.Estimated, "手がかりがないので Node.js の慣習の値（未確認）", "8080", "80");
        }

        // ゲームサーバー（Socket.IO）のポート：EXPOSE が2つあれば、画面でない方
        var appPort = values["app.port"].Value;
        var otherExposed = exposed.Where(e => e.Value.ToString(CultureInfo.InvariantCulture) != appPort).ToList();
        if (otherExposed.Count == 1)
        {
            Set("app.server_port", otherExposed[0].Value.ToString(CultureInfo.InvariantCulture), Certainty.Estimated, "Dockerfile:" + otherExposed[0].Line.ToString(CultureInfo.InvariantCulture) + " の EXPOSE（公開ポートでない方）", appPort);
        }
        else
        {
            Set("app.server_port", appPort, Certainty.Estimated, "公開ポートと同じとみなした");
        }

        if (!values.ContainsKey("public_endpoint.port"))
        {
            Set("public_endpoint.port", appPort, Certainty.Estimated, "公開ポートの手がかりがないので、アプリのポートと同じにした（未確認）");
        }

        // 本番のホスト名：リポジトリからは分からない。中立な名前にし、検証環境と分かる名前にしない（作業指示書 制約5）
        Set("public_endpoint.host", "app.example.com", Certainty.Estimated, "リポジトリから分からないので中立な名前（未確認。本番と同じ名前にする）");

        // DB の場所
        DetectDatabase(appRepo, workspaces, docker, values, Set, notes);

        // ヘルスチェック
        if (compose?.HealthPath is { } health)
        {
            Set("app.health_path", health.Value, Certainty.Certain, $"{compose.File}:{health.Line} の healthcheck");
        }
        else if (HealthRoute(appRepo, workspaces) is { } route)
        {
            Set("app.health_path", route.Value, Certainty.Estimated, route.Evidence, "/");
        }
        else
        {
            Set("app.health_path", "/", Certainty.Estimated, "ヘルスチェックの経路が見つからないので /（未確認）");
        }

        // Socket.IO のパス
        if (SocketPath(appRepo, workspaces) is { } socketPath)
        {
            Set("app.socketio_path", socketPath.Value, Certainty.Certain, socketPath.Evidence, Toggle(socketPath.Value));
        }
        else
        {
            Set("app.socketio_path", "/socket.io/", Certainty.Estimated, "path の指定がないので Socket.IO の既定（末尾の / は、通らなければもう一方を試す）", "/socket.io");
        }

        // 外部サービスへの依存（環境変数）
        foreach (var (name, evidence) in EnvReferences(appRepo, workspaces))
        {
            if (ExternalEnvName().IsMatch(name) && name is not ("DATABASE_URL" or "DB_PATH" or "PORT" or "HOST" or "HOSTNAME" or "NODE_ENV"))
            {
                external.Add(new ExternalDependency(name, "環境変数", evidence));
            }
        }

        return new PlumbingResult(values, env, docker?.From.Where(f => !f.Value.Contains('@', StringComparison.Ordinal) && !f.Value.Equals("scratch", StringComparison.OrdinalIgnoreCase)).Select(f => f.Value).Distinct(StringComparer.Ordinal).ToList() ?? [], external, notes);
    }

    private static string Toggle(string path) => path.EndsWith('/') ? path.TrimEnd('/') : path + "/";

    /// <summary>プロジェクト名（小文字の英数字、- と _）。</summary>
    public static string ProjectName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var last = name.Contains('/', StringComparison.Ordinal) ? name[(name.LastIndexOf('/') + 1)..] : name;
        var cleaned = NonName().Replace(last.ToLowerInvariant(), "-").Trim('-', '_');
        return cleaned.Length == 0 || !char.IsAsciiLetterLower(cleaned[0]) ? "app" + (cleaned.Length == 0 ? string.Empty : "-" + cleaned) : cleaned;
    }

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static JsonObject? ReadJson(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> Workspaces(string root, JsonObject? package)
    {
        var patterns = package?["workspaces"] switch
        {
            JsonArray array => array.Select(n => n?.ToString()).OfType<string>().ToList(),
            JsonObject obj when obj["packages"] is JsonArray array => array.Select(n => n?.ToString()).OfType<string>().ToList(),
            _ => [],
        };
        var result = new List<string>();
        foreach (var pattern in patterns)
        {
            if (pattern.EndsWith("/*", StringComparison.Ordinal))
            {
                var parent = Path.Combine(root, pattern[..^2]);
                if (Directory.Exists(parent))
                {
                    result.AddRange(Directory.GetDirectories(parent).Where(d => File.Exists(Path.Combine(d, "package.json"))).Order(StringComparer.Ordinal));
                }
            }
            else if (File.Exists(Path.Combine(root, pattern, "package.json")))
            {
                result.Add(Path.Combine(root, pattern));
            }
        }

        return result;
    }

    /// <summary>行番号つきの値。</summary>
    public readonly record struct Located<T>(T Value, int Line);

    /// <summary>Dockerfile の最後の段（本番のイメージ）の要点。</summary>
    public sealed record DockerfileInfo(
        IReadOnlyList<Located<string>> From,
        Located<string>? User,
        IReadOnlyList<Located<int>> Expose,
        Located<string>? Cmd,
        IReadOnlyDictionary<string, Located<string>> Env,
        string? Workdir);

    /// <summary>Dockerfile を読む（行の継続を考える。最後の FROM 以降を本番の段とする）。</summary>
    public static DockerfileInfo ParseDockerfile(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var instructions = new List<(string Text, int Line)>();
        var buffer = string.Empty;
        var start = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (buffer.Length == 0 && (trimmed.StartsWith('#') || trimmed.Length == 0))
            {
                continue;
            }

            if (buffer.Length == 0)
            {
                start = i + 1;
            }

            if (line.TrimEnd().EndsWith('\\'))
            {
                buffer += line.TrimEnd()[..^1] + " ";
                continue;
            }

            instructions.Add((buffer + line, start));
            buffer = string.Empty;
        }

        var from = new List<Located<string>>();
        Located<string>? user = null;
        var expose = new List<Located<int>>();
        Located<string>? cmd = null;
        var env = new Dictionary<string, Located<string>>(StringComparer.Ordinal);
        string? workdir = null;
        foreach (var (text, line) in instructions)
        {
            var parts = text.Trim().Split((char[])[' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            var keyword = parts[0].ToUpperInvariant();
            var rest = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            switch (keyword)
            {
                case "FROM":
                    var image = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => !t.StartsWith("--", StringComparison.Ordinal)) ?? rest;
                    from.Add(new Located<string>(image, line));

                    // 新しい段：本番の段の値だけを残す
                    user = null;
                    expose.Clear();
                    cmd = null;
                    env.Clear();
                    workdir = null;
                    break;
                case "USER":
                    user = new Located<string>(rest.Split(':')[0], line);
                    break;
                case "EXPOSE":
                    foreach (var token in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (int.TryParse(token.Split('/')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
                        {
                            expose.Add(new Located<int>(port, line));
                        }
                    }

                    break;
                case "CMD":
                case "ENTRYPOINT" when cmd == null:
                    cmd = new Located<string>(CommandText(rest), line);
                    break;
                case "ENV":
                    foreach (var (name, value) in EnvPairs(rest))
                    {
                        env[name] = new Located<string>(value, line);
                    }

                    break;
                case "WORKDIR":
                    workdir = rest;
                    break;
            }
        }

        return new DockerfileInfo(from, user, expose, cmd, env, workdir);
    }

    /// <summary>コマンドを environment.yaml の command の形（JSON の配列の文字列）にする。</summary>
    private static string CommandText(string rest)
    {
        if (rest.StartsWith('['))
        {
            try
            {
                if (JsonNode.Parse(rest) is JsonArray array)
                {
                    return "[" + string.Join(", ", array.Select(n => JsonSerializer.Serialize(n?.ToString() ?? string.Empty))) + "]";
                }
            }
            catch (JsonException)
            {
            }
        }

        return "[" + string.Join(", ", rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => JsonSerializer.Serialize(t))) + "]";
    }

    private static IEnumerable<(string Name, string Value)> EnvPairs(string rest)
    {
        if (!rest.Contains('=', StringComparison.Ordinal))
        {
            var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                yield return (parts[0], parts[1].Trim().Trim('"'));
            }

            yield break;
        }

        foreach (Match match in EnvPair().Matches(rest))
        {
            yield return (match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value);
        }
    }

    /// <summary>compose のファイルから読んだもの。</summary>
    private sealed record ComposeInfo(
        string File,
        Located<string>? Command,
        IReadOnlyDictionary<string, Located<string>> Environment,
        Located<int>? HostPort,
        Located<int>? ContainerPort,
        Located<string>? HealthPath);

    private static ComposeInfo? FindCompose(string root)
    {
        var candidates = Directory.GetFiles(root, "*.yml").Concat(Directory.GetFiles(root, "*.yaml"))
            .Where(f => Path.GetFileName(f).Contains("compose", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f).Contains("staging", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f).Contains("prod", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f, StringComparer.Ordinal);
        ComposeInfo? best = null;
        foreach (var file in candidates)
        {
            YamlMappingNode? document;
            try
            {
                var stream = new YamlStream();
                using var reader = new StringReader(File.ReadAllText(file));
                stream.Load(reader);
                document = stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode : null;
            }
            catch (YamlDotNet.Core.YamlException)
            {
                continue;
            }

            if (document?.Children.TryGetValue(new YamlScalarNode("services"), out var servicesNode) != true || servicesNode is not YamlMappingNode services)
            {
                continue;
            }

            foreach (var (_, serviceNode) in services.Children)
            {
                if (serviceNode is not YamlMappingNode service)
                {
                    continue;
                }

                var name = Path.GetFileName(file);
                YamlNode? Get(string key) => service.Children.TryGetValue(new YamlScalarNode(key), out var n) ? n : null;
                Located<string>? command = Get("command") switch
                {
                    YamlScalarNode s when s.Value != null => new Located<string>(CommandText(s.Value), (int)s.Start.Line),
                    YamlSequenceNode seq => new Located<string>("[" + string.Join(", ", seq.Children.OfType<YamlScalarNode>().Select(c => JsonSerializer.Serialize(c.Value ?? string.Empty))) + "]", (int)seq.Start.Line),
                    _ => null,
                };
                var environment = new Dictionary<string, Located<string>>(StringComparer.Ordinal);
                switch (Get("environment"))
                {
                    case YamlMappingNode map:
                        foreach (var (k, v) in map.Children)
                        {
                            environment[((YamlScalarNode)k).Value ?? string.Empty] = new Located<string>((v as YamlScalarNode)?.Value ?? string.Empty, (int)k.Start.Line);
                        }

                        break;
                    case YamlSequenceNode seq:
                        foreach (var item in seq.Children.OfType<YamlScalarNode>())
                        {
                            var pair = (item.Value ?? string.Empty).Split('=', 2);
                            environment[pair[0]] = new Located<string>(pair.Length > 1 ? pair[1] : string.Empty, (int)item.Start.Line);
                        }

                        break;
                }

                Located<int>? hostPort = null;
                Located<int>? containerPort = null;
                if (Get("ports") is YamlSequenceNode ports && ports.Children.FirstOrDefault() is YamlScalarNode firstPort && firstPort.Value is { } mapping)
                {
                    var pieces = mapping.Split(':');
                    if (pieces.Length >= 2 && int.TryParse(pieces[^1].Split('/')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cport) && int.TryParse(pieces[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hport))
                    {
                        containerPort = new Located<int>(cport, (int)firstPort.Start.Line);
                        hostPort = new Located<int>(hport, (int)firstPort.Start.Line);
                    }
                }

                Located<string>? health = null;
                if (Get("healthcheck") is YamlMappingNode check && check.Children.TryGetValue(new YamlScalarNode("test"), out var test))
                {
                    var text = test is YamlSequenceNode t ? string.Join(' ', t.Children.OfType<YamlScalarNode>().Select(c => c.Value)) : (test as YamlScalarNode)?.Value ?? string.Empty;
                    if (HealthUrl().Match(text) is { Success: true } url)
                    {
                        health = new Located<string>(url.Groups[1].Value.Length == 0 ? "/" : url.Groups[1].Value, (int)test.Start.Line);
                    }
                }

                var info = new ComposeInfo(name, command, environment, hostPort, containerPort, health);
                if (best == null || (best.ContainerPort == null && containerPort != null))
                {
                    best = info;
                }
            }

            if (best?.ContainerPort != null)
            {
                return best;
            }
        }

        return best;
    }

    private static IEnumerable<string> CodeFiles(string root, IReadOnlyList<string> workspaces)
    {
        var dirs = new List<string> { root };
        dirs.AddRange(workspaces);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in dirs)
        {
            foreach (var file in Walk(dir, dir == root && workspaces.Count > 0 ? 1 : 6))
            {
                if (seen.Add(file))
                {
                    yield return file;
                }
            }
        }
    }

    private static IEnumerable<string> Walk(string dir, int depth)
    {
        if (depth < 0 || !Directory.Exists(dir))
        {
            yield break;
        }

        foreach (var file in Directory.GetFiles(dir).Order(StringComparer.Ordinal))
        {
            if (CodeExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && !file.EndsWith(".d.ts", StringComparison.Ordinal) && new FileInfo(file).Length < 512 * 1024)
            {
                yield return file;
            }
        }

        foreach (var sub in Directory.GetDirectories(dir).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(sub);
            if (SkipDirs.Contains(name, StringComparer.Ordinal) || name.StartsWith('.') || name.Equals("test", StringComparison.OrdinalIgnoreCase) || name.Equals("tests", StringComparison.OrdinalIgnoreCase) || name == "__tests__")
            {
                continue;
            }

            foreach (var file in Walk(sub, depth - 1))
            {
                yield return file;
            }
        }
    }

    private static (string Value, string Evidence)? SocketPath(string root, IReadOnlyList<string> workspaces)
    {
        foreach (var file in CodeFiles(root, workspaces))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains("new Server(", StringComparison.Ordinal) && !lines[i].Contains("socketIo(", StringComparison.Ordinal) && !lines[i].Contains("require('socket.io')(", StringComparison.Ordinal))
                {
                    continue;
                }

                // 同じ呼び出しの数行の中の path: '...'
                var window = string.Join('\n', lines.Skip(i).Take(12));
                if (SocketPathOption().Match(window) is { Success: true } match)
                {
                    return (match.Groups[1].Value, $"{Rel(root, file)}:{i + 1}");
                }
            }
        }

        return null;
    }

    private static (string Value, string Evidence)? HealthRoute(string root, IReadOnlyList<string> workspaces)
    {
        foreach (var file in CodeFiles(root, workspaces))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (HealthRouteCall().Match(lines[i]) is { Success: true } match)
                {
                    return (match.Groups[1].Value, $"{Rel(root, file)}:{i + 1}");
                }
            }
        }

        return null;
    }

    private static (string Value, string Evidence)? ListenPort(string root, IReadOnlyList<string> workspaces)
    {
        foreach (var file in CodeFiles(root, workspaces))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (PortDefault().Match(lines[i]) is { Success: true } match)
                {
                    return (match.Groups[1].Value, $"{Rel(root, file)}:{i + 1}（PORT の既定値）");
                }
            }
        }

        return null;
    }

    private static IEnumerable<(string Name, string Evidence)> EnvReferences(string root, IReadOnlyList<string> workspaces)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in CodeFiles(root, workspaces))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in EnvReference().Matches(lines[i]))
                {
                    var name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    if (seen.Add(name))
                    {
                        yield return (name, $"{Rel(root, file)}:{i + 1}");
                    }
                }
            }
        }
    }

    private static void DetectDatabase(string root, IReadOnlyList<string> workspaces, DockerfileInfo? docker, Dictionary<string, DetectedValue> values, Action<string, string, string, string, string[]> set, List<string> notes)
    {
        var workdir = docker?.Workdir ?? "/app";

        // Prisma：datasource の provider と url（env("X") なら Dockerfile の ENV X）。file: のパスは schema.prisma のあるディレクトリを基準にする
        foreach (var dir in new[] { root }.Concat(workspaces))
        {
            var schema = Path.Combine(dir, "prisma", "schema.prisma");
            if (!File.Exists(schema))
            {
                continue;
            }

            var text = File.ReadAllText(schema);
            var provider = PrismaProvider().Match(text);
            if (provider.Success && provider.Groups[1].Value != "sqlite")
            {
                notes.Add($"Prisma の DB が SQLite ではありません（{provider.Groups[1].Value}）。いまのフレームワークは SQLite のファイルだけを読めます");
                return;
            }

            var url = PrismaUrl().Match(text);
            string? file = null;
            var evidence = Rel(root, schema);
            if (url.Success && url.Groups[1].Success && docker?.Env.TryGetValue(url.Groups[1].Value, out var fromEnv) == true)
            {
                file = fromEnv.Value;
                evidence += $" の url = env(\"{url.Groups[1].Value}\")、Dockerfile:{fromEnv.Line} の ENV";
            }
            else if (url.Success && url.Groups[2].Success)
            {
                file = url.Groups[2].Value;
            }

            if (file != null && file.StartsWith("file:", StringComparison.Ordinal))
            {
                var relative = file["file:".Length..];
                var schemaDir = CombineUnix(workdir, Rel(root, Path.GetDirectoryName(schema) ?? dir));
                var full = relative.StartsWith('/') ? relative : CombineUnix(schemaDir, relative);
                set("app.data_dir", UnixDirectory(full), Certainty.Certain, evidence, []);
                set("app.db_file", UnixFileName(full), Certainty.Certain, evidence, []);
                return;
            }

            set("app.data_dir", CombineUnix(workdir, Rel(root, Path.GetDirectoryName(schema) ?? dir)), Certainty.Estimated, evidence + "（DB のファイルの場所は未確認）", []);
            set("app.db_file", "dev.db", Certainty.Estimated, evidence + "（DB のファイルの名前は未確認）", []);
            return;
        }

        // node:sqlite、better-sqlite3、sqlite3：Dockerfile の ENV のうち .db で終わる値
        if (docker != null)
        {
            foreach (var (name, value) in docker.Env)
            {
                if (value.Value.EndsWith(".db", StringComparison.Ordinal) || value.Value.EndsWith(".sqlite", StringComparison.Ordinal) || value.Value.EndsWith(".sqlite3", StringComparison.Ordinal))
                {
                    var full = value.Value.StartsWith("file:", StringComparison.Ordinal) ? value.Value["file:".Length..] : value.Value;
                    full = full.StartsWith('/') ? full : CombineUnix(workdir, full);
                    set("app.data_dir", UnixDirectory(full), Certainty.Certain, $"Dockerfile:{value.Line} の ENV {name}", []);
                    set("app.db_file", UnixFileName(full), Certainty.Certain, $"Dockerfile:{value.Line} の ENV {name}", []);
                    return;
                }
            }
        }

        // コードの中の '/app/data/x.db' のような文字列
        foreach (var file in CodeFiles(root, workspaces))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (DbPathLiteral().Match(lines[i]) is { Success: true } match)
                {
                    var full = match.Groups[1].Value;
                    full = full.StartsWith('/') ? full : CombineUnix(workdir, full);
                    set("app.data_dir", UnixDirectory(full), Certainty.Estimated, $"{Rel(root, file)}:{i + 1}", []);
                    set("app.db_file", UnixFileName(full), Certainty.Estimated, $"{Rel(root, file)}:{i + 1}", []);
                    return;
                }
            }
        }

        set("app.data_dir", CombineUnix(workdir, "data"), Certainty.Estimated, "DB の場所が見つからない（未確認）", [CombineUnix(workdir, "prisma"), workdir]);
        set("app.db_file", "app.db", Certainty.Estimated, "DB のファイルが見つからない（未確認）", ["dev.db", "db.sqlite"]);
    }

    private static string CombineUnix(string a, string b)
    {
        var parts = new List<string>();
        foreach (var piece in (a.TrimEnd('/') + "/" + b).Split('/'))
        {
            if (piece is "" or ".")
            {
                continue;
            }

            if (piece == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }

                continue;
            }

            parts.Add(piece);
        }

        return "/" + string.Join('/', parts);
    }

    private static string UnixDirectory(string path) => path.Contains('/', StringComparison.Ordinal) ? (path[..path.LastIndexOf('/')] is { Length: > 0 } d ? d : "/") : ".";

    private static string UnixFileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    [GeneratedRegex("[^a-z0-9_-]+")]
    private static partial Regex NonName();

    [GeneratedRegex("([A-Za-z_][A-Za-z0-9_]*)=(?:\"([^\"]*)\"|(\\S*))")]
    private static partial Regex EnvPair();

    [GeneratedRegex("https?://(?:localhost|127\\.0\\.0\\.1)(?::\\d+)?(/[^\\s\"']*)?")]
    private static partial Regex HealthUrl();

    [GeneratedRegex("path\\s*:\\s*['\"`](/[^'\"`]*)['\"`]")]
    private static partial Regex SocketPathOption();

    [GeneratedRegex("\\.(?:get|use|route)\\(\\s*['\"`](/(?:api/)?(?:health|healthz|healthcheck|status|ping|livez|readyz))['\"`]")]
    private static partial Regex HealthRouteCall();

    [GeneratedRegex("process\\.env\\.PORT\\s*(?:\\|\\||\\?\\?)\\s*['\"]?(\\d{2,5})")]
    private static partial Regex PortDefault();

    [GeneratedRegex("process\\.env\\.([A-Z][A-Z0-9_]*)|process\\.env\\[['\"]([A-Z][A-Z0-9_]*)['\"]\\]")]
    private static partial Regex EnvReference();

    [GeneratedRegex("_(URL|URI|HOST|ENDPOINT|KEY|SECRET|TOKEN|DSN|API|WEBHOOK)(_|$)|^(SMTP|SENTRY|STRIPE|AWS|GCP|FIREBASE|REDIS|S3)_")]
    private static partial Regex ExternalEnvName();

    [GeneratedRegex("datasource\\s+\\w+\\s*\\{[^}]*?provider\\s*=\\s*\"([a-z]+)\"", RegexOptions.Singleline)]
    private static partial Regex PrismaProvider();

    [GeneratedRegex("datasource\\s+\\w+\\s*\\{[^}]*?url\\s*=\\s*(?:env\\(\"([A-Z_][A-Z0-9_]*)\"\\)|\"([^\"]+)\")", RegexOptions.Singleline)]
    private static partial Regex PrismaUrl();

    [GeneratedRegex("['\"`]((?:/|\\./)[A-Za-z0-9_./-]+\\.(?:db|sqlite|sqlite3))['\"`]")]
    private static partial Regex DbPathLiteral();
}
