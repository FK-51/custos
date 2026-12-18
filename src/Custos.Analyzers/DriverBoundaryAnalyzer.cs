using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Custos.Analyzers;

/// <summary>
/// ドライバは事実を報告するだけにする（アダプタ適合キットの作業指示書 制約3）。ドライバのプロジェクトから、
/// 判定の名前空間（所見 Finding、適合テスト、検証設定、結果、登録簿、統計、共通コアの判定の部品）を参照したら、ビルドを失敗させる。
/// ドライバが使ってよいのは、事実の形（Custos.Core.Facts）、ドライバの契約（Custos.Core.Drivers）、自分の名前空間（Custos.Drivers.*）、
/// Web 群の生の記録と枠の読み書き（Custos.Web.Wire）、コンテナの中の RPC の土台（Custos.Agent.Common）、
/// Custos.Core.Util のうち Json・Hashing・CustosException だけ。ほかの Custos.* はすべて禁じる（許すものを並べる形にして、新しい判定の名前空間も自動で禁じる）。
/// ドライバのプロジェクトは、MSBuild の CustosLayer が driver（Directory.Build.props が drivers/ の下のプロジェクトに付ける）か、
/// アセンブリの名前が Custos.Drivers. で始まるもの。
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DriverBoundaryAnalyzer : DiagnosticAnalyzer
{
    private const string Category = "CustosDriverBoundary";

    /// <summary>判定の名前空間（許していない Custos.* の型や名前空間）を参照した。</summary>
    public static readonly DiagnosticDescriptor ForbiddenSymbolRule = new DiagnosticDescriptor(
        "CUS010",
        "ドライバから判定の名前空間を参照しない",
        "ドライバから {0} を参照しない（作業指示書 制約3：ドライバは事実を報告するだけにし、判定の型を参照しない）",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>判定の部品のアセンブリを参照した。</summary>
    public static readonly DiagnosticDescriptor ForbiddenAssemblyRule = new DiagnosticDescriptor(
        "CUS011",
        "ドライバから判定の部品のアセンブリを参照しない",
        "ドライバから {0} を参照しない（作業指示書 制約3）",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true, description: null, helpLinkUri: null, customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly ImmutableArray<string> AllowedNamespaces = ImmutableArray.Create(
        "Custos.Core.Facts",
        "Custos.Core.Drivers",
        "Custos.Drivers",
        "Custos.Web.Wire",
        "Custos.Agent.Common");

    private static readonly ImmutableArray<string> AllowedUtilTypes = ImmutableArray.Create(
        "Custos.Core.Util.Json",
        "Custos.Core.Util.Hashing",
        "Custos.Core.Util.CustosException");

    private static readonly ImmutableArray<string> ForbiddenAssemblies = ImmutableArray.Create(
        "Custos.Verification",
        "Custos.Registry",
        "Custos.Statistics",
        "Custos.Web",
        "Custos.Web.SocketIO",
        "Custos.Cli");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(ForbiddenSymbolRule, ForbiddenAssemblyRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (!IsDriver(start.Compilation, start.Options))
            {
                return;
            }

            start.RegisterCompilationEndAction(CheckReferences);
            start.RegisterSyntaxNodeAction(AnalyzeName, SyntaxKind.IdentifierName, SyntaxKind.GenericName);
            start.RegisterSyntaxNodeAction(AnalyzeUsing, SyntaxKind.UsingDirective);
        });
    }

    /// <summary>ドライバのコンパイルか。</summary>
    private static bool IsDriver(Compilation compilation, AnalyzerOptions options)
    {
        if (options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.CustosLayer", out var layer)
            && string.Equals(layer, "driver", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = compilation.AssemblyName ?? string.Empty;
        return name.StartsWith("Custos.Drivers.", StringComparison.Ordinal);
    }

    private static void CheckReferences(CompilationAnalysisContext context)
    {
        foreach (var assembly in context.Compilation.ReferencedAssemblyNames)
        {
            if (ForbiddenAssemblies.Contains(assembly.Name))
            {
                context.ReportDiagnostic(Diagnostic.Create(ForbiddenAssemblyRule, Location.None, assembly.Name));
            }
        }
    }

    private static void AnalyzeUsing(SyntaxNodeAnalysisContext context)
    {
        var directive = (UsingDirectiveSyntax)context.Node;
        if (directive.Name == null)
        {
            return;
        }

        var symbol = context.SemanticModel.GetSymbolInfo(directive.Name, context.CancellationToken).Symbol;
        var forbidden = symbol == null ? null : ForbiddenName(symbol);
        if (forbidden != null)
        {
            context.ReportDiagnostic(Diagnostic.Create(ForbiddenSymbolRule, directive.Name.GetLocation(), forbidden));
        }
    }

    private static void AnalyzeName(SyntaxNodeAnalysisContext context)
    {
        // using の名前は AnalyzeUsing が見る（同じ場所を二度報告しない）
        if (context.Node.FirstAncestorOrSelf<UsingDirectiveSyntax>() != null)
        {
            return;
        }

        var info = context.SemanticModel.GetSymbolInfo(context.Node, context.CancellationToken);
        var symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (symbol == null)
        {
            return;
        }

        var forbidden = ForbiddenName(symbol);
        if (forbidden != null)
        {
            context.ReportDiagnostic(Diagnostic.Create(ForbiddenSymbolRule, context.Node.GetLocation(), forbidden));
        }
    }

    /// <summary>禁じた名前なら、その表示名。許すなら null。</summary>
    private static string? ForbiddenName(ISymbol symbol)
    {
        switch (symbol)
        {
            case INamespaceSymbol ns:
                return ForbiddenNamespace(ns.ToDisplayString(), allowParents: true) ? ns.ToDisplayString() : null;
            case INamedTypeSymbol type:
                return ForbiddenType(type) ? type.ToDisplayString() : null;
            case IAliasSymbol alias:
                return ForbiddenName(alias.Target);
            default:
                var containing = symbol.ContainingType;
                while (containing != null)
                {
                    if (ForbiddenType(containing))
                    {
                        return containing.ToDisplayString();
                    }

                    containing = containing.ContainingType;
                }

                return null;
        }
    }

    private static bool ForbiddenType(INamedTypeSymbol type)
    {
        var original = type.OriginalDefinition;
        var outer = original;
        while (outer.ContainingType != null)
        {
            outer = outer.ContainingType;
        }

        var ns = outer.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        if (ns == "Custos.Core.Util")
        {
            return !AllowedUtilTypes.Contains(outer.ToDisplayString());
        }

        if (ForbiddenNamespace(ns, allowParents: false))
        {
            return true;
        }

        // 型引数（List<Finding> など）も見る
        foreach (var argument in type.TypeArguments.OfType<INamedTypeSymbol>())
        {
            if (ForbiddenType(argument))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Custos.* のうち、許した名前空間とその下でないもの。allowParents なら、許した名前空間の親（Custos、Custos.Core、Custos.Web）も許す
    /// （修飾名の途中に出てくる名前空間。型を置ける場所としては許さない）。
    /// </summary>
    private static bool ForbiddenNamespace(string ns, bool allowParents)
    {
        if (ns != "Custos" && !ns.StartsWith("Custos.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var allowed in AllowedNamespaces)
        {
            if (ns == allowed || ns.StartsWith(allowed + ".", StringComparison.Ordinal) || (allowParents && allowed.StartsWith(ns + ".", StringComparison.Ordinal)))
            {
                return false;
            }
        }

        // Custos.Core.Util は名前空間としては許し、型ごとに見る
        return ns != "Custos.Core.Util";
    }
}
