// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests.FeatureCatalog;

[Trait("Category", "Architecture")]
public sealed class GaSurfaceProvingTestFloorTests
{
    private const int MinProvingTests = 5;

    [ArchitectureTest]
    public void EveryAdvertisedGaKey_MeetsTheReleaseGateEvidenceBar()
    {
        var advertised = LoadAdvertisedGaKeys();

        advertised.Should().NotBeEmpty(
            "a matrix with zero advertised-GA keys is treated as BLOCKED by the release gate, never a pass");

        var failures = new List<string>();
        foreach (var capability in advertised)
        {
            var key = capability.GetProperty("key").GetString()!;

            if (capability.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                && status.GetString() == "internal")
            {
                failures.Add($"{key}: declared internal (ruling R29) but advertised as GA");
                continue;
            }

            var proving = capability.TryGetProperty("provingTestCount", out var count)
                && count.ValueKind == JsonValueKind.Number
                ? count.GetInt32()
                : 0;
            if (proving < MinProvingTests)
            {
                failures.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{key}: provingTestCount={proving} below floor {MinProvingTests}"));
            }

            if (capability.TryGetProperty("cite", out var cite) && cite.ValueKind == JsonValueKind.Array)
            {
                foreach (var suite in cite.EnumerateArray())
                {
                    var passRate = suite.TryGetProperty("passRate", out var rate)
                        && rate.ValueKind == JsonValueKind.Number
                        ? rate.GetDouble()
                        : 0d;
                    if (passRate < 100d)
                    {
                        failures.Add(string.Create(
                            CultureInfo.InvariantCulture,
                            $"{key}: CITE suite {suite.GetProperty("suite").GetString()} at {passRate}% (<100%)"));
                    }
                }
            }
        }

        failures.Should().BeEmpty(
            "every capability key the matrix advertises as GA (implemented > 0, surfaced) must carry at "
            + "least {0} proving tests and 100% on every joined CITE suite, or honua-release's docs gate "
            + "(tools/check_ga_surface.py) fails. Add real proving tests (feature-catalog proving_tests), "
            + "or demote the key with a reviewed capability-maturity-overrides.v1.json row citing the "
            + "decision, then regenerate the matrix.",
            MinProvingTests);
    }

    private static readonly HashSet<string> NonGaStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "preview", "experimental", "internal", "deferred"
    };

    [ArchitectureTest]
    public void EveryAdvertisedGaKey_HasAtLeastOneExplicitSecurityProvingTest()
    {
        var catalog = JsonSerializer.Deserialize(
            File.ReadAllText(FeatureCatalogPaths.CommittedArtifactPath()),
            FeatureCatalogJsonContext.Default.FeatureCatalog)!;
        var securityByCapability = catalog.Entries
            .GroupBy(static entry => entry.Capability, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.SelectMany(static entry => entry.SecurityTests).Distinct(StringComparer.Ordinal).Count(),
                StringComparer.Ordinal);

        var missing = LoadAdvertisedGaKeys()
            .Where(static capability => !IsNonGaStatus(capability))
            .Select(static capability => capability.GetProperty("key").GetString()!)
            .Where(key => securityByCapability.GetValueOrDefault(key) == 0)
            .OrderBy(static key => key, StringComparer.Ordinal)
            .ToArray();

        missing.Should().BeEmpty(
            "every GA capability must have at least one proving test explicitly marked with [SecurityTest] or [Trait(\"Category\", \"Security\")]");
    }

    private static bool IsNonGaStatus(JsonElement capability)
        => capability.TryGetProperty("status", out var status)
           && status.ValueKind == JsonValueKind.String
           && status.GetString() is { } value
           && NonGaStatuses.Contains(value);

    private static List<JsonElement> LoadAdvertisedGaKeys()
    {
        var path = Path.Join(ArchitectureTestHelpers.ResolveRepositoryRoot(),
            "docs", "gis", "data", "capability-matrix.v1.json");
        using var matrix = JsonDocument.Parse(File.ReadAllText(path));

        var advertised = new List<JsonElement>();
        foreach (var capability in matrix.RootElement.GetProperty("capabilities").EnumerateArray())
        {
            if (capability.TryGetProperty("noSurface", out var noSurface)
                && noSurface.ValueKind is not (JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined)
                && !(noSurface.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(noSurface.GetString())))
            {
                continue;
            }

            var implemented = capability.TryGetProperty("maturity", out var maturity)
                && maturity.ValueKind == JsonValueKind.Object
                && maturity.TryGetProperty("implemented", out var tier)
                && tier.ValueKind == JsonValueKind.Number
                ? tier.GetInt32()
                : 0;
            if (implemented > 0)
            {
                advertised.Add(capability.Clone());
            }
        }

        return advertised;
    }
}
