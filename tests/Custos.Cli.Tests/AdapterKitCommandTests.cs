using System.Text.Json.Nodes;
using Custos.Cli.Commands;
using Custos.Cli.Kit;

namespace Custos.Cli.Tests;

/// <summary>適合キットの記録と、取り込みの条件（custos adapter accept）。</summary>
public sealed class AdapterKitCommandTests
{
    private static JsonObject Record(string set = "all", bool passed = true, bool complete = true, bool dirty = false, string driver = "d1", string kit = "k1") => new()
    {
        ["kind"] = "adapter-verify",
        ["driver"] = "web-socketio",
        ["set"] = set,
        ["passed"] = passed,
        ["complete"] = complete,
        ["versions"] = new JsonObject { ["framework_dirty"] = dirty, ["driver"] = driver, ["kit"] = kit, ["in_app_part_override"] = null },
    };

    [Fact]
    public void SavedRecordsCarryAHashThatDetectsEdits()
    {
        var dir = Directory.CreateTempSubdirectory("custos-kit-record-");
        try
        {
            var record = Record();
            var path = KitPlaces.SaveRecord(dir.FullName, "verify", record);
            var saved = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidOperationException(path);
            Assert.True(KitPlaces.RecordIntact(saved));
            saved["passed"] = false;
            Assert.False(KitPlaces.RecordIntact(saved));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void OnlyACompletePassingAllSetRunOfTheCurrentVersionsCanBeAccepted()
    {
        var dir = Directory.CreateTempSubdirectory("custos-kit-accept-");
        try
        {
            JsonObject Saved(JsonObject r) => JsonNode.Parse(File.ReadAllText(KitPlaces.SaveRecord(dir.FullName, "verify", r))) as JsonObject ?? throw new InvalidOperationException();
            Assert.Empty(AdapterAuthorCommands.AcceptanceProblems(Saved(Record()), "d1", "k1"));
            Assert.Contains("--set all でない", AdapterAuthorCommands.AcceptanceProblems(Saved(Record(set: "visible")), "d1", "k1"));
            Assert.Contains("不合格", AdapterAuthorCommands.AcceptanceProblems(Saved(Record(passed: false)), "d1", "k1"));
            Assert.Contains(AdapterAuthorCommands.AcceptanceProblems(Saved(Record(complete: false)), "d1", "k1"), p => p.Contains("全検査", StringComparison.Ordinal));
            Assert.Contains(AdapterAuthorCommands.AcceptanceProblems(Saved(Record(dirty: true)), "d1", "k1"), p => p.Contains("手元に変更", StringComparison.Ordinal));
            Assert.Contains(AdapterAuthorCommands.AcceptanceProblems(Saved(Record()), "d2", "k1"), p => p.Contains("ドライバの版", StringComparison.Ordinal));
            Assert.Contains(AdapterAuthorCommands.AcceptanceProblems(Saved(Record()), "d1", "k2"), p => p.Contains("キットの版", StringComparison.Ordinal));
            var edited = Saved(Record());
            edited["trials"] = 1;
            Assert.Contains(AdapterAuthorCommands.AcceptanceProblems(edited, "d1", "k1"), p => p.Contains("ハッシュ", StringComparison.Ordinal));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void HiddenSubjectsMustLiveOutsideThePublicRepository()
    {
        var framework = Environment.GetEnvironmentVariable("CUSTOS_FRAMEWORK_REPO") ?? Custos.Core.Util.Workspace.FindFrameworkRepo();
        var inside = Path.Combine(framework, "kit");
        Assert.Throws<Custos.Core.Util.CustosException>(() => KitPlaces.Subjects(framework, inside, "web-socketio", "hidden", null));
        var visible = KitPlaces.Subjects(framework, null, "web-socketio", "visible", null);
        Assert.Contains(visible, s => s.Name == "cardgame" && !s.Hidden);
    }
}
