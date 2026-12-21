// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;

namespace Honua.Ai.AiBuilder.Fixtures;

internal sealed class AiBuilderFixtureCatalog
{
    private const string SpatialQueryResource = "Honua.Ai.AiBuilder.Fixtures.spatial-query-contract-v1.json";

    public AiBuilderFixtureCatalog()
    {
        Scenarios = LoadScenarios(SpatialQueryResource);
    }

    public IReadOnlyList<AiBuilderScenario> Scenarios { get; }

    internal static string Normalize(string value) => value.Trim().ToLowerInvariant();

    private static List<AiBuilderScenario> LoadScenarios(string resourceName)
    {
        var assembly = typeof(AiBuilderFixtureCatalog).Assembly;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"AI-builder fixture resource '{resourceName}' is missing from the assembly. "
                + "Confirm the EmbeddedResource entry in Honua.Ai.csproj is correct.");

        using var document = JsonDocument.Parse(stream);
        var scenarios = new List<AiBuilderScenario>();
        foreach (var scenario in document.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            scenarios.Add(new AiBuilderScenario(
                Case: scenario.GetProperty("case").GetString() ?? string.Empty,
                Prompt: scenario.GetProperty("prompt").GetString() ?? string.Empty,
                Root: scenario.Clone()));
        }

        return scenarios;
    }
}

internal sealed record AiBuilderScenario(
    string Case,
    string Prompt,
    JsonElement Root);
