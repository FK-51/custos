using Custos.Core.Config;
using Custos.Core.Onboarding;

namespace Custos.Core.Tests;

/// <summary>配管の自動検出（設計書 第24.9節、作業指示書 タスク4）。アプリのリポジトリは読むだけ。</summary>
public sealed class PlumbingDetectorTests : IDisposable
{
    private readonly string _app = Path.Combine(Path.GetTempPath(), "custos-plumbing-" + Guid.NewGuid().ToString("N"));

    public PlumbingDetectorTests() => Directory.CreateDirectory(_app);

    public void Dispose() => Directory.Delete(_app, recursive: true);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_app, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _app);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void ReferenceAppStyleDockerfileOnly()
    {
        var result = PlumbingDetector.Detect(Path.Combine(ConfigDefaultsTests.RepositoryRoot(), "reference-app"));
        Assert.Equal("3000", result.Get("app.port")?.Value);
        Assert.Equal(Certainty.Certain, result.Get("app.port")?.Certainty);
        Assert.Equal("/app/data", result.Get("app.data_dir")?.Value);
        Assert.Equal("ref.db", result.Get("app.db_file")?.Value);
        Assert.Equal("[\"node\", \"server.js\"]", result.Get("app.command")?.Value);
        Assert.Equal("node", result.Get("app.user")?.Value);
        Assert.Equal(["/socket.io/", "/socket.io"], result.Get("app.socketio_path")?.Candidates);
        Assert.Empty(result.UnpinnedImages);
    }

    [Fact]
    public void ComposeWorkspacesAndPrisma()
    {
        Write("package.json", """{ "name": "@acme/cards", "workspaces": ["packages/*"], "scripts": { "start": "turbo run start" } }""");
        Write("turbo.json", "{}");
        Write("packages/server/package.json", """{ "name": "server", "dependencies": { "socket.io": "^4.8.0", "stripe": "^15.0.0" } }""");
        Write("packages/server/prisma/schema.prisma", "generator client {\n  provider = \"prisma-client-js\"\n}\ndatasource db {\n  provider = \"sqlite\"\n  url = env(\"DATABASE_URL\")\n}\n");
        Write("packages/server/src/index.ts", "const io = new Server(http, {\n  path: '/ws/',\n});\napp.get('/healthz', (q, r) => r.send('ok'));\nconst key = process.env.MAIL_API_KEY;\n");
        Write("Dockerfile", "FROM node:20-slim AS base\nWORKDIR /app\nRUN npm ci\nFROM node:20-slim\nWORKDIR /app\nENV NODE_ENV=production \\\n    DATABASE_URL=file:./cards.db\nUSER node\nEXPOSE 3000 3001\nCMD [\"npm\", \"run\", \"start\"]\n");
        Write("prod.compose.yml", "services:\n  app:\n    command: npm start\n    environment:\n      NODE_ENV: production\n    ports:\n      - \"8443:3001\"\n");

        var result = PlumbingDetector.Detect(_app);
        Assert.Equal("cards", result.Get("project")?.Value);
        Assert.Equal("3001", result.Get("app.port")?.Value);
        Assert.Equal("3000", result.Get("app.server_port")?.Value);
        Assert.Equal("8443", result.Get("public_endpoint.port")?.Value);
        Assert.Equal("/app/packages/server/prisma", result.Get("app.data_dir")?.Value);
        Assert.Equal("cards.db", result.Get("app.db_file")?.Value);
        Assert.Equal("/ws/", result.Get("app.socketio_path")?.Value);
        Assert.Equal("/healthz", result.Get("app.health_path")?.Value);
        Assert.Equal("[\"npm\", \"start\"]", result.Get("app.command")?.Value);
        Assert.Equal(["node:20-slim"], result.UnpinnedImages);
        Assert.Contains(result.External, d => d.Name == "stripe");
        Assert.Contains(result.External, d => d.Name == "MAIL_API_KEY");
        Assert.Contains(result.Notes, n => n.Contains("turbo.json", StringComparison.Ordinal));
        Assert.Equal("production", result.Environment["NODE_ENV"].Value);
    }

    [Fact]
    public void TheWrittenFilesPassTheConfigCheckAndMarkUnconfirmedValues()
    {
        var result = PlumbingDetector.Detect(Path.Combine(ConfigDefaultsTests.RepositoryRoot(), "reference-app"));
        var dir = Path.Combine(_app, "verify", "config");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "app.yaml"), InitWriter.AppYaml("refapp"));
        File.WriteAllText(Path.Combine(dir, "environment.yaml"), InitWriter.EnvironmentYaml(result, new Dictionary<string, string>()));
        var loaded = ConfigLoader.Load(dir);
        Assert.True(loaded.Ok, string.Join("\n", loaded.FormatErrors.Concat(loaded.ReferenceErrors)));
        var config = loaded.Require();
        Assert.Equal(3000, config.Environment.App.Port);
        Assert.Equal("/app/data", config.Environment.App.DataDir);

        var unconfirmed = InitWriter.Unconfirmed(dir);
        Assert.Contains(unconfirmed, u => u.File == "environment.yaml" && u.Text.StartsWith("host:", StringComparison.Ordinal));
        Assert.Contains(unconfirmed, u => u.File == "app.yaml" && u.Text.StartsWith("criticality:", StringComparison.Ordinal));
        Assert.DoesNotContain(unconfirmed, u => u.Text.StartsWith("db_file:", StringComparison.Ordinal));

        // 候補を試すとき：値だけを書き換え、コメントは残す
        var yaml = File.ReadAllText(Path.Combine(dir, "environment.yaml"));
        var replaced = InitWriter.Replace(yaml, "app.socketio_path", "/socket.io");
        Assert.Contains("  socketio_path: /socket.io   # 根拠", replaced, StringComparison.Ordinal);
        Assert.Contains("  port: 3000   # 根拠：公開ポート", InitWriter.Replace(yaml, "app.port", "3000"), StringComparison.Ordinal);
        Assert.Contains("\"server\\\\.js\"", InitWriter.ActivationJson(result), StringComparison.Ordinal);
    }

    [Fact]
    public void DockerfileFinalStageOnly()
    {
        var info = PlumbingDetector.ParseDockerfile(["FROM node:20 AS build", "EXPOSE 9999", "USER root", "FROM node:20-slim", "ENV PORT 4000", "EXPOSE 4000/tcp", "CMD node app.js"]);
        Assert.Equal([4000], info.Expose.Select(e => e.Value));
        Assert.Null(info.User);
        Assert.Equal("4000", info.Env["PORT"].Value);
        Assert.Equal("[\"node\", \"app.js\"]", info.Cmd?.Value);
        Assert.Equal(2, info.From.Count);
    }
}
