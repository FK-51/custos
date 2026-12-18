using System.Collections.Immutable;
using Custos.Core.Facts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Custos.Analyzers.Tests;

/// <summary>
/// ドライバから判定の名前空間を参照したらエラーにする規則（アダプタ適合キットの作業指示書 制約3、タスク2の3）。
/// コンパイルの中で解析器を動かして確かめる。ビルドが本当に失敗することは <see cref="DriverBoundaryBuildTests"/> で確かめる。
/// </summary>
public sealed class DriverBoundaryAnalyzerTests
{
    [Fact]
    public async Task DriverMustNotCreateFindings()
    {
        var diagnostics = await AnalyzeAsync("Custos.Drivers.Sample", """
            namespace Custos.Drivers.Sample;
            public static class Bad
            {
                public static Custos.Core.Judging.Finding Make() =>
                    Custos.Core.Judging.Finding.Create("d", "r", Custos.Core.Config.Severity.High, 1, "c", "s", null, null, "l");
            }
            """);
        Assert.Contains(diagnostics, d => d.Id == "CUS010" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("Custos.Core.Judging.Finding", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UsingAJudgingNamespaceIsAnError()
    {
        var diagnostics = await AnalyzeAsync("Custos.Drivers.Sample", """
            using Custos.Core.Judging;
            namespace Custos.Drivers.Sample;
            public static class Bad { }
            """);
        Assert.Contains(diagnostics, d => d.Id == "CUS010");
    }

    [Fact]
    public async Task FactsAndTheContractAreAllowed()
    {
        var diagnostics = await AnalyzeAsync("Custos.Drivers.Sample", """
            using System.Collections.Generic;
            using Custos.Core.Drivers;
            using Custos.Core.Facts;
            using Custos.Core.Util;
            namespace Custos.Drivers.Sample;
            public static class Good
            {
                public static string Canonical(MessageFact fact) => FactJson.Canonical(fact.Payload) + Hashing.Sha256Hex("x");
                public static IReadOnlyList<Fact> Read(IDriver driver) => driver.Facts(0);
                public static string Json() => Custos.Core.Util.Json.SerializeCompact(1);
                public static void Fail() => throw new CustosException("x");
            }
            """);
        Assert.Empty(diagnostics.Where(d => d.Id is "CUS010" or "CUS011"));
    }

    [Fact]
    public async Task OnlySomeUtilTypesAreAllowed()
    {
        var diagnostics = await AnalyzeAsync("Custos.Drivers.Sample", """
            namespace Custos.Drivers.Sample;
            public static class Bad
            {
                public static string Where(Custos.Core.Util.Workspace workspace) => workspace.DataDir;
            }
            """);
        Assert.Contains(diagnostics, d => d.Id == "CUS010" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("Workspace", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InferredTypesAreChecked()
    {
        // var で受けても、推論された型（Severity）を見る
        var diagnostics = await AnalyzeAsync("Custos.Drivers.Sample", """
            namespace Custos.Drivers.Sample;
            public static class Bad
            {
                public static object Severity()
                {
                    var high = System.Enum.Parse<Custos.Core.Config.Severity>("High");
                    return high;
                }
            }
            """);
        Assert.Contains(diagnostics, d => d.Id == "CUS010");
    }

    [Fact]
    public async Task OtherProjectsAreNotChecked()
    {
        var diagnostics = await AnalyzeAsync("Custos.Verification", """
            namespace Custos.Verification;
            public static class Judge
            {
                public static Custos.Core.Config.Severity High => Custos.Core.Config.Severity.High;
            }
            """);
        Assert.Empty(diagnostics.Where(d => d.Id is "CUS010" or "CUS011"));
    }

    [Fact]
    public async Task TheLayerPropertyMarksADriverWhateverItsName()
    {
        var diagnostics = await AnalyzeAsync("SomeDriver", """
            namespace SomeDriver;
            public static class Bad
            {
                public static Custos.Core.Config.Severity High => Custos.Core.Config.Severity.High;
            }
            """, layer: "driver");
        Assert.Contains(diagnostics, d => d.Id == "CUS010");
    }

    [Fact]
    public async Task ReferencingAJudgingAssemblyIsAnError()
    {
        // Custos.Registry という名前のアセンブリを参照するだけで、使っていなくても誤りにする
        var registry = CSharpCompilation.Create(
            "Custos.Registry",
            [CSharpSyntaxTree.ParseText("namespace Custos.Registry { public static class R { } }", cancellationToken: TestContext.Current.CancellationToken)],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        Assert.True(registry.Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success);
        var reference = MetadataReference.CreateFromImage(image.ToArray());
        var diagnostics = await AnalyzeAsync("Custos.Drivers.Sample", "namespace Custos.Drivers.Sample; public static class Ok { public static object R => typeof(Custos.Registry.R); }", extra: reference);
        Assert.Contains(diagnostics, d => d.Id == "CUS011");
    }

    private static ImmutableArray<MetadataReference> References()
    {
        var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return [.. trusted.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)), MetadataReference.CreateFromFile(typeof(Fact).Assembly.Location)];
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string assemblyName, string source, string? layer = null, MetadataReference? extra = null)
    {
        var references = References();
        if (extra != null)
        {
            references = references.Add(extra);
        }

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), cancellationToken: TestContext.Current.CancellationToken)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var compileErrors = compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(compileErrors.Count == 0, string.Join("\n", compileErrors));
        var options = new AnalyzerOptions([], new LayerOptions(layer));
        var withAnalyzers = compilation.WithAnalyzers([new DriverBoundaryAnalyzer()], options);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>build_property.CustosLayer を渡すための設定。</summary>
    private sealed class LayerOptions(string? layer) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(layer);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options(null);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options(null);
    }

    private sealed class Options(string? layer) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
        {
            value = key == "build_property.CustosLayer" ? layer : null;
            return value != null;
        }
    }
}
