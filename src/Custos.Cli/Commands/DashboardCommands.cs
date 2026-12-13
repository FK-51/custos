using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Custos.Core.Results;
using Custos.Core.Util;
using Custos.Registry.Bugs;

namespace Custos.Cli.Commands;

/// <summary>
/// custos dashboard：検証の状況を見る画面（人間向け）。結果の保存先（results/runs）、成熟度、登録簿の件数を、ブラウザで見られるようにする。
/// 読むだけで、何も書かない。待ち受けはループバックだけ（結果と登録簿は管理側のものなので、ほかの機械には見せない。設計書 第12.6節）。
/// 画面は数秒ごとに読み直すので、実行中のコマンド（封をしていない実行）の進み具合も見える。
/// </summary>
public static class DashboardCommands
{
    /// <summary>既定の口。</summary>
    public const int DefaultPort = 8765;

    /// <summary>封をしていない実行が、この時間より長くファイルを書いていなければ「止まった疑い」とする。</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);

    /// <summary>custos dashboard [--port 8765] [--host 127.0.0.1]：画面を出す。Ctrl+C で止める。</summary>
    public static async Task<int> RunAsync(CliContext context, CliArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);
        var port = (int)args.Number("port", DefaultPort);
        var host = args.Get("host") ?? "127.0.0.1";
        if (host is not ("127.0.0.1" or "localhost" or "[::1]"))
        {
            throw new CustosException($"--host はループバック（127.0.0.1、localhost、[::1]）だけです：{host}（結果と登録簿をほかの機械に見せない）");
        }

        var source = new DashboardData(context.Workspace, () => context.ConfigResult);
        using var listener = new HttpListener();
        var prefix = $"http://{host}:{port.ToString(CultureInfo.InvariantCulture)}/";
        listener.Prefixes.Add(prefix);
        listener.Start();
        CliContext.Out($"検証の状況：{prefix}（Ctrl+C で止める）");
        CliContext.Out($"結果の保存先：{context.Workspace.ResultsDir}");
        using var registration = cancellationToken.Register(listener.Stop);
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext request;
            try
            {
                request = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(source, request), CancellationToken.None);
        }

        return 0;
    }

    private static async Task HandleAsync(DashboardData source, HttpListenerContext http)
    {
        var response = http.Response;
        try
        {
            var path = http.Request.Url?.AbsolutePath ?? "/";
            if (http.Request.HttpMethod != "GET")
            {
                await WriteAsync(response, 405, "text/plain; charset=utf-8", "GET だけです").ConfigureAwait(false);
                return;
            }

            if (path == "/")
            {
                await WriteAsync(response, 200, "text/html; charset=utf-8", DashboardPage.Html).ConfigureAwait(false);
                return;
            }

            var query = http.Request.QueryString;
            JsonNode? body = path switch
            {
                "/api/overview" => source.Overview(),
                "/api/runs" => source.Runs(query["kind"], (int)Math.Clamp(long.Parse(query["limit"] ?? "200", CultureInfo.InvariantCulture), 1, 2000)),
                "/api/verify" => source.VerifyChain(),
                "/api/registry" => source.Registry(),
                _ when path.StartsWith("/api/runs/", StringComparison.Ordinal) && path.EndsWith("/file", StringComparison.Ordinal) =>
                    source.FileText(path["/api/runs/".Length..^"/file".Length], query["path"] ?? string.Empty),
                _ when path.StartsWith("/api/runs/", StringComparison.Ordinal) => source.Run(path["/api/runs/".Length..]),
                _ => null,
            };
            if (body == null)
            {
                await WriteAsync(response, 404, "application/json; charset=utf-8", "{\"error\":\"not found\"}").ConfigureAwait(false);
                return;
            }

            await WriteAsync(response, 200, "application/json; charset=utf-8", body.ToJsonString(Json.Compact)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CustosException or IOException or JsonException or FormatException or OverflowException or UnauthorizedAccessException or InvalidOperationException)
        {
            var error = new JsonObject { ["error"] = e.Message };
            await WriteAsync(response, 400, "application/json; charset=utf-8", error.ToJsonString()).ConfigureAwait(false);
        }
        catch (HttpListenerException)
        {
            // 画面の側が先に閉じた
        }
    }

    private static async Task WriteAsync(HttpListenerResponse response, int status, string contentType, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = status;
        response.ContentType = contentType;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'";
        response.ContentLength64 = bytes.Length;
        try
        {
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        }
        finally
        {
            response.Close();
        }
    }
}

/// <summary>画面に渡す値を、結果の保存先と登録簿から読む（読むだけ）。</summary>
public sealed class DashboardData
{
    private readonly Workspace _workspace;
    private readonly Func<Custos.Core.Config.ConfigLoadResult> _config;

    /// <summary>作る。config は設定の読み込み（読めなくても画面は出す）。</summary>
    public DashboardData(Workspace workspace, Func<Custos.Core.Config.ConfigLoadResult> config)
    {
        _workspace = workspace;
        _config = config;
    }

    private string RunsDir => Path.Combine(_workspace.ResultsDir, "runs");

    /// <summary>全体の様子：アプリ、場所、状態ごとの件数、種類ごとの最新、実行中のもの、最新の適合テストと成熟度、最新のテスト用API の自己検査。</summary>
    public JsonObject Overview()
    {
        var runs = ListRuns();
        var app = new JsonObject();
        try
        {
            if (_config().Config is { } config)
            {
                app["name"] = config.App.Name;
                app["adapter"] = config.App.Adapter;
                app["test_api"] = config.App.TestApi.ToString().ToLowerInvariant();
                app["description"] = config.App.Description;
                app["adapter_available"] = AdapterCatalog.Names.Contains(config.App.Adapter, StringComparer.Ordinal);
                app["adapters"] = new JsonArray(AdapterCatalog.Names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
            }
        }
        catch (CustosException e)
        {
            app["error"] = e.Message;
        }

        var counts = new JsonObject();
        foreach (var group in runs.GroupBy(r => Status(r)).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            counts[group.Key] = group.Count();
        }

        var kinds = new JsonArray();
        foreach (var group in runs.GroupBy(r => r.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var latest = group.First();
            kinds.Add(new JsonObject
            {
                ["kind"] = group.Key,
                ["count"] = group.Count(),
                ["latest_id"] = latest.Id,
                ["latest_status"] = Status(latest),
                ["latest_at"] = latest.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            });
        }

        var running = new JsonArray();
        foreach (var run in runs.Where(r => r.Status == "running"))
        {
            running.Add(Summary(run));
        }

        var overview = new JsonObject
        {
            ["now"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["app"] = app,
            ["workspace"] = new JsonObject
            {
                ["verify_repo"] = _workspace.VerifyRepo,
                ["data_dir"] = _workspace.DataDir,
                ["app_repo"] = _workspace.AppRepo,
                ["framework_repo"] = _workspace.FrameworkRepo,
            },
            ["total"] = runs.Count,
            ["counts"] = counts,
            ["kinds"] = kinds,
            ["running"] = running,
        };
        if (runs.FirstOrDefault(r => r.Kind == "conformance" && r.Status != "running") is { } conformance)
        {
            overview["conformance"] = Summary(conformance);
            if (ReadJson(conformance.Id, "maturity.json") is JsonObject maturity)
            {
                overview["maturity"] = maturity;
            }
        }

        if (runs.FirstOrDefault(r => r.Kind == "testapi" && r.Status != "running") is { } testapi)
        {
            overview["testapi"] = Summary(testapi);
            overview["testapi_items"] = (ReadJson(testapi.Id, "testapi.json") as JsonObject)?["items"]?.DeepClone();
        }

        var kit = Path.Combine(_workspace.DataDir, "kit", "records");
        if (Directory.Exists(kit))
        {
            overview["kit_records"] = Directory.EnumerateFiles(kit, "*.json").Count();
        }

        return overview;
    }

    /// <summary>実行の一覧（新しい順）。kind で絞れる。</summary>
    public JsonArray Runs(string? kind, int limit)
    {
        var list = new JsonArray();
        foreach (var run in ListRuns().Where(r => string.IsNullOrEmpty(kind) || r.Kind == kind).Take(limit))
        {
            list.Add(Summary(run));
        }

        return list;
    }

    /// <summary>実行1つの中身：付帯情報、ファイルの一覧、読み解ける結果（適合テスト、テスト用API、所見、成熟度）、最初の Markdown。</summary>
    public JsonObject? Run(string id)
    {
        var dir = RunDir(id);
        if (dir == null)
        {
            return null;
        }

        var meta = ReadMeta(dir);
        if (meta == null)
        {
            return null;
        }

        var detail = Summary(meta);
        var files = new JsonArray();
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Take(500))
        {
            var info = new FileInfo(file);
            files.Add(new JsonObject { ["path"] = Path.GetRelativePath(dir, file).Replace('\\', '/'), ["size"] = info.Length });
        }

        detail["files"] = files;
        detail["labels"] = JsonSerializer.SerializeToNode(meta.Labels, Json.Options);
        detail["config_hash"] = meta.ConfigHash;
        detail["judge_hash"] = meta.JudgeHash;
        detail["framework_version"] = meta.FrameworkVersion;
        detail["sealed"] = File.Exists(Path.Combine(dir, "manifest.json"));
        if (ReadJson(id, "conformance.json") is JsonObject conformance)
        {
            detail["conformance"] = ConformanceRows(conformance);
            detail["usable_capabilities"] = conformance["usable_capabilities"]?.DeepClone();
        }

        if (ReadJson(id, "testapi.json") is JsonObject testapi)
        {
            detail["testapi"] = testapi["items"]?.DeepClone();
        }

        if (ReadJson(id, "maturity.json") is JsonObject maturity)
        {
            detail["maturity"] = maturity;
        }

        if (ReadJson(id, "findings.json") is JsonArray findings)
        {
            detail["findings"] = new JsonArray(findings.Take(200).Select(f => f?.DeepClone()).ToArray());
            detail["findings_total"] = findings.Count;
        }

        var markdown = Directory.EnumerateFiles(dir, "*.md").Order(StringComparer.Ordinal).FirstOrDefault();
        if (markdown != null && new FileInfo(markdown).Length <= 256 * 1024)
        {
            detail["markdown_path"] = Path.GetFileName(markdown);
            detail["markdown"] = System.IO.File.ReadAllText(markdown);
        }

        return detail;
    }

    /// <summary>実行の中のファイル1つ（文字として。大きいものは先頭だけ）。</summary>
    public JsonObject? FileText(string id, string relative)
    {
        var dir = RunDir(id);
        if (dir == null || relative.Length == 0)
        {
            return null;
        }

        var full = Path.GetFullPath(Path.Combine(dir, relative));
        if (!full.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !System.IO.File.Exists(full))
        {
            return null;
        }

        var info = new FileInfo(full);
        using var stream = info.OpenRead();
        var buffer = new byte[Math.Min(info.Length, 512 * 1024)];
        stream.ReadExactly(buffer);
        var text = Encoding.UTF8.GetString(buffer);
        var binary = text.Contains('\0', StringComparison.Ordinal);
        return new JsonObject
        {
            ["path"] = relative,
            ["size"] = info.Length,
            ["truncated"] = info.Length > buffer.Length,
            ["binary"] = binary,
            ["text"] = binary ? string.Empty : text,
        };
    }

    /// <summary>結果の改ざんの検査（custos results verify と同じ）。</summary>
    public JsonObject VerifyChain()
    {
        var problems = new RunStore(_workspace.ResultsDir).Verify();
        return new JsonObject
        {
            ["ok"] = problems.Count == 0,
            ["problems"] = new JsonArray(problems.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            ["checked_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>登録簿の件数（直したもの、残っているもの、見つけた者ごと）と新しい10件。登録簿がなければ exists: false。</summary>
    public JsonObject Registry()
    {
        if (!System.IO.File.Exists(_workspace.RegistryPath))
        {
            return new JsonObject { ["exists"] = false };
        }

        var bugs = BugRegistry.OpenAdmin(_workspace.RegistryPath).List();
        var byFinder = new JsonObject();
        foreach (var group in bugs.GroupBy(b => b.FoundBy).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            byFinder[group.Key] = group.Count();
        }

        var recent = new JsonArray();
        foreach (var bug in bugs.OrderByDescending(b => b.FoundAt).Take(10))
        {
            recent.Add(new JsonObject
            {
                ["id"] = bug.Id,
                ["title"] = bug.Title,
                ["severity"] = bug.Severity,
                ["found_by"] = bug.FoundBy,
                ["found_at"] = bug.FoundAt.ToString("O", CultureInfo.InvariantCulture),
                ["fixed"] = bug.FixedIn != null,
            });
        }

        return new JsonObject
        {
            ["exists"] = true,
            ["total"] = bugs.Count,
            ["fixed"] = bugs.Count(b => b.FixedIn != null),
            ["open"] = bugs.Count(b => b.FixedIn == null),
            ["by_finder"] = byFinder,
            ["recent"] = recent,
        };
    }

    /// <summary>実行の状態。封をしていない実行が長くファイルを書いていなければ stale（止まった疑い。custos results close で閉じる）。</summary>
    public string Status(RunMetadata run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Status != "running")
        {
            return run.Status;
        }

        var last = LastActivity(run.Id);
        return last != null && DateTimeOffset.UtcNow - last.Value > DashboardCommands.StaleAfter ? "stale" : "running";
    }

    private JsonObject Summary(RunMetadata run)
    {
        var last = LastActivity(run.Id);
        var end = run.FinishedAt ?? DateTimeOffset.UtcNow;
        var summary = new JsonObject
        {
            ["id"] = run.Id,
            ["number"] = run.Number,
            ["kind"] = run.Kind,
            ["status"] = Status(run),
            ["started_at"] = run.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            ["finished_at"] = run.FinishedAt?.ToString("O", CultureInfo.InvariantCulture),
            ["duration_seconds"] = Math.Round((end - run.StartedAt).TotalSeconds, 1),
            ["last_activity"] = last?.ToString("O", CultureInfo.InvariantCulture),
        };
        if (run.Labels.TryGetValue("note", out var note))
        {
            summary["note"] = note;
        }

        if (Headline(run) is { } headline)
        {
            summary["headline"] = headline;
        }

        return summary;
    }

    /// <summary>一覧に出す一言（読み解ける結果があるものだけ）。</summary>
    private string? Headline(RunMetadata run)
    {
        if (ReadJson(run.Id, "conformance.json") is JsonObject conformance && conformance["results"] is JsonArray results)
        {
            var verdicts = results.OfType<JsonObject>().Select(r => r["verdict"]?.GetValue<string>() ?? "?").ToList();
            return Counts(verdicts) + (conformance["required_all_passed"]?.GetValueKind() == JsonValueKind.True ? "（必須はすべて合格）" : string.Empty);
        }

        if (ReadJson(run.Id, "testapi.json") is JsonObject testapi && testapi["items"] is JsonArray items)
        {
            return Counts(items.OfType<JsonObject>().Select(i => i["status"]?.GetValue<string>() ?? "?").ToList());
        }

        if (ReadJson(run.Id, "findings.json") is JsonArray findings)
        {
            return $"所見 {findings.Count.ToString(CultureInfo.InvariantCulture)} 件";
        }

        return null;
    }

    private static string Counts(IReadOnlyList<string> values) =>
        string.Join("・", values.GroupBy(v => v).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count().ToString(CultureInfo.InvariantCulture)}"));

    private static JsonArray ConformanceRows(JsonObject conformance)
    {
        var info = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in (conformance["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (item["id"]?.GetValue<string>() is { } id)
            {
                info[id] = item;
            }
        }

        var rows = new JsonArray();
        foreach (var result in (conformance["results"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = result["id"]?.GetValue<string>() ?? "?";
            info.TryGetValue(id, out var item);
            rows.Add(new JsonObject
            {
                ["id"] = id,
                ["title"] = item?["title"]?.DeepClone(),
                ["kind"] = item?["kind"]?.DeepClone(),
                ["target"] = item?["target"]?.DeepClone(),
                ["verdict"] = result["verdict"]?.DeepClone(),
                ["summary"] = result["summary"]?.DeepClone(),
                ["duration_seconds"] = result["duration_seconds"]?.DeepClone(),
                ["evidence"] = result["evidence"]?.DeepClone(),
            });
        }

        return rows;
    }

    private List<RunMetadata> ListRuns()
    {
        if (!Directory.Exists(RunsDir))
        {
            return [];
        }

        var runs = new List<RunMetadata>();
        foreach (var dir in Directory.EnumerateDirectories(RunsDir))
        {
            if (ReadMeta(dir) is { } meta)
            {
                runs.Add(meta);
            }
        }

        return runs.OrderByDescending(r => r.Number).ToList();
    }

    private static RunMetadata? ReadMeta(string dir)
    {
        var path = Path.Combine(dir, "run.json");
        if (!System.IO.File.Exists(path))
        {
            return null;
        }

        try
        {
            return Json.Deserialize<RunMetadata>(System.IO.File.ReadAllText(path));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private string? RunDir(string id)
    {
        if (id.Length == 0 || id.Contains('/', StringComparison.Ordinal) || id.Contains('\\', StringComparison.Ordinal) || id.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var dir = Path.GetFullPath(Path.Combine(RunsDir, id));
        return Directory.Exists(dir) ? dir : null;
    }

    private JsonNode? ReadJson(string id, string relative)
    {
        var dir = RunDir(id);
        if (dir == null)
        {
            return null;
        }

        var path = Path.Combine(dir, relative);
        if (!System.IO.File.Exists(path) || new FileInfo(path).Length > 8 * 1024 * 1024)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(System.IO.File.ReadAllText(path));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private DateTimeOffset? LastActivity(string id)
    {
        var dir = RunDir(id);
        if (dir == null)
        {
            return null;
        }

        DateTime? latest = null;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Take(5000))
        {
            var time = System.IO.File.GetLastWriteTimeUtc(file);
            if (latest == null || time > latest)
            {
                latest = time;
            }
        }

        return latest == null ? null : new DateTimeOffset(latest.Value, TimeSpan.Zero);
    }
}
