using Custos.Core.Config;
using Custos.Core.Onboarding;

namespace Custos.Core.Tests;

/// <summary>
/// アプリに依らない設定の既定値（設計書 第24.12節）と、導入中の扱い（第24.11節：必須は app.yaml と environment.yaml だけ、
/// state.yaml はスキーマから作る、authority.yaml がなければ空の権威マップ、宣言のない可視範囲は「本人だけ」）。
/// </summary>
public sealed class ConfigDefaultsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "custos-defaults-" + Guid.NewGuid().ToString("N"));

    public ConfigDefaultsTests()
    {
        Directory.CreateDirectory(_dir);
        foreach (var file in Directory.GetFiles(Path.Combine(RepositoryRoot(), "reference-app", "verify", "config")))
        {
            File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        }
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Custos.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }

    [Fact]
    public void WithoutFilesTheDefaultsAreUsed()
    {
        var config = ConfigLoader.Load(_dir).Require();
        Assert.NotNull(config.Sampling);
        Assert.Equal(0.95, config.Sampling.Confidence, 6);
        Assert.Equal(["core_flow", "display", "security", "visual"], config.Sampling.Categories.Keys.Order(StringComparer.Ordinal));
        Assert.NotNull(config.Performance);
        Assert.Empty(config.Performance.Slo);
        Assert.NotNull(config.Agents);
        Assert.Equal("claude-sonnet-5-5", config.Agents.Roles["config_author"].Model);
        Assert.Contains(config.Agents.Differ, d => d.SequenceEqual(["developer", "config_author"]));

        // 既定値もハッシュに入る
        Assert.Contains("defaults/sampling.yaml", config.FileHashes.Keys);
        Assert.Contains("defaults/agents.yaml", config.FileHashes.Keys);
        Assert.All(config.Effective.Where(e => e.Name != "state.yaml"), e => Assert.Equal("default", e.Origin));
    }

    [Fact]
    public void AFileOverridesOnlyWhatItWrites()
    {
        File.WriteAllText(Path.Combine(_dir, "sampling.yaml"), "version: 1\nconfidence: 99%\ncategories:\n  security: { error_upper: 0.5% }\n");
        var config = ConfigLoader.Load(_dir).Require();
        Assert.NotNull(config.Sampling);
        Assert.Equal(0.99, config.Sampling.Confidence, 6);
        Assert.Equal(0.7, config.Sampling.MinVerifierSensitivity, 6);
        Assert.Equal(ErrorUpperMode.Fixed, config.Sampling.Categories["security"].Mode);
        Assert.Equal(ErrorUpperMode.Auto, config.Sampling.Categories["core_flow"].Mode);

        var effective = Assert.Single(config.Effective, e => e.Name == "sampling.yaml");
        Assert.Equal("merged", effective.Origin);
        Assert.Equal("sampling.yaml", effective.Provenance["confidence"]);
        Assert.Equal(ConfigDefaults.DefaultSource, effective.Provenance["min_verifier_sensitivity"]);
        Assert.Equal("sampling.yaml", effective.Provenance["categories.security.error_upper"]);
        Assert.Equal(ConfigDefaults.DefaultSource, effective.Provenance["categories.display.error_upper"]);

        var text = ConfigDefaults.Render(effective);
        Assert.Contains("confidence: 99%  # sampling.yaml", text, StringComparison.Ordinal);
        Assert.Contains("min_verifier_sensitivity: 0.7  # 既定値", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ARoleIsReplacedAsAWholeSoNoOtherVendorsModelRemains()
    {
        File.WriteAllText(Path.Combine(_dir, "agents.yaml"), "version: 1\nroles:\n  fixer: { agent: codex }\n");
        var config = ConfigLoader.Load(_dir).Require();
        Assert.NotNull(config.Agents);
        Assert.Equal(new RoleAssignment("fixer", "codex", null), config.Agents.Roles["fixer"]);
        Assert.Equal("claude-opus-5-5", config.Agents.Roles["verifier"].Model);

        // リストは丸ごと置き換える
        File.WriteAllText(Path.Combine(_dir, "agents.yaml"), "version: 1\nroles: {}\nconstraints:\n  - differ: [explorer, verifier]\n");
        var replaced = ConfigLoader.Load(_dir).Require();
        Assert.NotNull(replaced.Agents);
        Assert.Single(replaced.Agents.Differ);
    }

    [Fact]
    public void TheHashChangesWithTheDefaultsUsed()
    {
        var before = ConfigLoader.Load(_dir).Require();
        File.WriteAllText(Path.Combine(_dir, "performance.yaml"), "version: 1\ncalibration: []\n");
        var after = ConfigLoader.Load(_dir).Require();
        Assert.NotEqual(before.Hash, after.Hash);
        Assert.Equal(before.FileHashes["defaults/performance.yaml"], after.FileHashes["defaults/performance.yaml"]);
    }

    [Fact]
    public void TheTemplateValuesAreTheDefaults()
    {
        // 既定値は、ひな形にあった値から、アプリに依存する値（SLO のプロファイル名など）を除いたもの
        var sampling = ConfigDefaults.Text("sampling.yaml");
        Assert.Contains("fallback_error_upper: 0.1%", sampling, StringComparison.Ordinal);
        Assert.DoesNotContain("mini-1", ConfigDefaults.Text("performance.yaml"), StringComparison.Ordinal);
        Assert.DoesNotContain("\nlog_sql:", ConfigDefaults.Text("replay.yaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyAppAndEnvironmentAreRequired()
    {
        File.Delete(Path.Combine(_dir, "state.yaml"));
        File.Delete(Path.Combine(_dir, "authority.yaml"));
        File.Delete(Path.Combine(_dir, "invariants.yaml"));
        File.Delete(Path.Combine(_dir, "security.yaml"));
        var loaded = ConfigLoader.Load(_dir);
        Assert.True(loaded.Ok, string.Join("\n", loaded.FormatErrors.Concat(loaded.ReferenceErrors)));
        var config = loaded.Require();
        Assert.Equal("none", config.StateOrigin);
        Assert.Empty(config.State.Keys);
        Assert.False(config.AuthorityDeclared);
        Assert.Contains(loaded.Warnings, w => w.Contains("authority.yaml がありません", StringComparison.Ordinal));

        // 宣言のない可視範囲は「本人だけ」。人間が書いていないので VisibilityDeclared は false
        var entry = config.Authority.Resolve("player.hand");
        Assert.Equal(Visibility.Owner, entry.Visibility);
        Assert.False(entry.VisibilityDeclared);

        File.Delete(Path.Combine(_dir, "app.yaml"));
        Assert.False(ConfigLoader.Load(_dir).Ok);
    }

    [Fact]
    public void TheGeneratedStateIsUsedWhenThereIsNoStateFile()
    {
        File.Delete(Path.Combine(_dir, "state.yaml"));
        File.Delete(Path.Combine(_dir, "authority.yaml"));
        File.Delete(Path.Combine(_dir, "invariants.yaml"));
        File.Delete(Path.Combine(_dir, "security.yaml"));
        var generated = Path.Combine(_dir + "-data", "generated");
        Directory.CreateDirectory(generated);
        try
        {
            var schema = new DbSchema(
            [
                new DbTable("Player", [new DbColumn("id", "TEXT", true, 1), new DbColumn("reconnectToken", "TEXT", false, 0), new DbColumn("wins", "INTEGER", true, 0)], []),
                new DbTable("RoomPlayer", [new DbColumn("roomId", "TEXT", true, 0), new DbColumn("playerId", "TEXT", true, 0)], [new DbForeignKey("playerId", "Player", "id")]),
                new DbTable("_prisma_migrations", [new DbColumn("id", "TEXT", true, 1)], []),
            ]);
            File.WriteAllText(Path.Combine(generated, "state.yaml"), schema.StateYaml("テスト"));
            var config = ConfigLoader.Load(_dir, generated).Require();
            Assert.Equal("generated", config.StateOrigin);
            Assert.Equal(["player.reconnect_token", "player.wins", "room_player.player_id", "room_player.room_id"], config.State.Keys.Keys.Order(StringComparer.Ordinal));
            Assert.Equal("SELECT \"id\", \"reconnectToken\" FROM \"Player\"", Assert.IsType<SqlSource>(config.State.Keys["player.reconnect_token"].Source).Sql);
            Assert.Equal("SELECT \"rowid\", \"roomId\" FROM \"RoomPlayer\"", Assert.IsType<SqlSource>(config.State.Keys["room_player.room_id"].Source).Sql);
            Assert.Equal(StateType.Integral, config.State.Keys["player.wins"].Type);
            Assert.Contains("generated/state.yaml", config.FileHashes.Keys);
        }
        finally
        {
            Directory.Delete(_dir + "-data", recursive: true);
        }
    }

    [Fact]
    public void DeclaredVisibilityIsTracked()
    {
        var config = ConfigLoader.Load(_dir).Require();
        Assert.True(config.Authority.Resolve("view.my_hands").VisibilityDeclared);
        Assert.False(config.Authority.Resolve("not.declared").VisibilityDeclared);

        // defaults に visibility を書けば、人間の宣言
        File.WriteAllText(Path.Combine(_dir, "authority.yaml"), File.ReadAllText(Path.Combine(_dir, "authority.yaml")).Replace("defaults: { authority: server, validation: full, scope: economy }", "defaults: { authority: server, validation: full, scope: economy, visibility: members }", StringComparison.Ordinal));
        var declared = ConfigLoader.Load(_dir).Require();
        Assert.True(declared.Authority.Resolve("not.declared").VisibilityDeclared);
        Assert.Equal(Visibility.Members, declared.Authority.Resolve("not.declared").Visibility);
    }

    [Fact]
    public void SnakeCaseNames()
    {
        Assert.Equal("game_log_action", DbSchema.SnakeCase("GameLogAction"));
        Assert.Equal("reconnect_token", DbSchema.SnakeCase("reconnectToken"));
        Assert.Equal("http_status", DbSchema.SnakeCase("HTTPStatus"));
        Assert.Equal("t_1st", DbSchema.SnakeCase("1st"));
    }
}
