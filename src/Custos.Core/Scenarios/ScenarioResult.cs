using System.Text.Json.Nodes;

namespace Custos.Core.Scenarios;

/// <summary>手順1つの結果。</summary>
public sealed record StepResult(int Index, string Kind, bool Ok, double Ms, string Detail, JsonNode? Data);

/// <summary>シナリオの実行結果。</summary>
public sealed record ScenarioResult(string Name, bool Ok, string? Error, IReadOnlyList<StepResult> Steps, IReadOnlyDictionary<string, JsonNode?> Variables, double Ms);
