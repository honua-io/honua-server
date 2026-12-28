// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests.FeatureCatalog;

[Trait("Category", "Architecture")]
public sealed class GaSurfaceProvingTestFloorTests
{
    private const int MinProvingTests = 5;
    private const int MinSecurityTests = 1;
    private const int DefaultFreshnessMaxAgeDays = 14;

    private static readonly HashSet<string> NonGaStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "preview", "experimental", "internal", "deferred", "planned", "partial"
    };

    private static readonly HashSet<string> ValidFreshnessStates = new(StringComparer.Ordinal)
    {
        "fresh", "stale", "unknown"
    };

    private static readonly HashSet<string> ValidGaParityValues = new(StringComparer.Ordinal)
    {
        "complete", "partial"
    };

    private static readonly Dictionary<string, string[]> CapabilityToCiteSuites = new(StringComparer.Ordinal)
    {
        ["serve.wms"] = ["WMS 1.3"],
        ["serve.wmts"] = ["WMTS 1.0"],
        ["serve.wcs"] = ["WCS 2.0"],
        ["serve.wfs"] = ["WFS 1.0", "WFS 1.1", "WFS 2.0"],
        ["serve.wps"] = ["WPS 2.0"],
        ["serve.ogc-api-features"] = ["OGC API Features 1.0"],
        ["serve.ogc-api-tiles"] = ["OGC API Tiles 1.0"],
        ["serve.sensorthings"] = ["SensorThings API 1.0"],
    };

    [ArchitectureTest]
    public void EveryAdvertisedGaKey_MeetsTheReleaseGateEvidenceBar()
    {
        using var matrix = JsonDocument.Parse(File.ReadAllText(MatrixPath()));
        var failures = ValidateMatrix(matrix.RootElement);

        failures.Should().BeEmpty(
            "every advertised GA capability must pass fail-closed validation across definition, availability, "
            + "maturity, and certification evidence cells (proving tests, security tests, CITE, parity, and "
            + "required client-interop freshness). Add the missing evidence or demote the key with a reviewed "
            + "capability-maturity-overrides.v1.json row, then regenerate the matrix.");
    }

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

        using var matrix = JsonDocument.Parse(File.ReadAllText(MatrixPath()));
        var missing = LoadAdvertisedGaKeys(matrix.RootElement)
            .Where(static capability => !IsNonGaStatus(capability))
            .Select(static capability => capability.GetProperty("key").GetString()!)
            .Where(key => securityByCapability.GetValueOrDefault(key) == 0)
            .OrderBy(static key => key, StringComparer.Ordinal)
            .ToArray();

        missing.Should().BeEmpty(
            "every GA capability must have at least one proving test explicitly marked with [SecurityTest] or [Trait(\"Category\", \"Security\")]");
    }

    [ArchitectureTest]
    public void ReleaseEvidenceValidator_FailsClosedOnMissingOrUnknownRequiredGaCells()
    {
        var root = JsonNode.Parse(File.ReadAllText(MatrixPath()))!.AsObject();

        AssertMutationFails(root, node =>
        {
            var wms = FindCapability(node, "serve.wms");
            wms["interop"]![0]!["freshness"]!["state"] = "unknown";
        }, "required interop cell");

        AssertMutationFails(root, node =>
        {
            FindCapability(node, "serve.wms")["cite"] = new JsonArray();
        }, "required CITE suite 'WMS 1.3' is missing");

        AssertMutationFails(root, node =>
        {
            FindCapability(node, "serve.wms")["securityTestCount"] = 0;
        }, "securityTestCount=0");

        AssertMutationFails(root, node =>
        {
            FindCapability(node, "serve.geoservices-featureserver")["parity"]![0]!["parity"] = "stub";
        }, "invalid parity 'stub'");

        AssertMutationFails(root, node =>
        {
            FindCapability(node, "serve.geoservices-imageserver")["manifestBindings"]![0]!["optInRequired"] = true;
        }, "not default-on GA");

        AssertMutationFails(root, node =>
        {
            node["evidenceFreshness"]!["anchor"] = null;
        }, "evidenceFreshness.anchor");
    }

    internal static List<string> ValidateMatrix(JsonElement root)
    {
        var failures = new List<string>();
        var advertised = LoadAdvertisedGaKeys(root);
        if (advertised.Count == 0)
        {
            failures.Add("capability matrix declares zero advertised GA capabilities");
            return failures;
        }

        var freshnessMeta = root.TryGetProperty("evidenceFreshness", out var meta) ? meta : default;
        foreach (var capability in advertised)
        {
            ValidateGaDefinitionAndMaturity(capability, failures);
            ValidateGaCertificationAndCounts(capability, failures);
            ValidateGaCiteAndParity(capability, failures);
            ValidateGaInterop(capability, freshnessMeta, failures);
        }

        return failures;
    }

    private static void ValidateGaDefinitionAndMaturity(JsonElement capability, List<string> failures)
    {
        var key = capability.GetProperty("key").GetString()!;
        if (IsNonGaStatus(capability))
        {
            failures.Add($"{key}: non-GA status '{capability.GetProperty("status").GetString()}' advertised as GA");
        }

        var releaseMaturity = TryGetString(capability, "releaseMaturity");
        if (!string.Equals(releaseMaturity, "ga", StringComparison.Ordinal))
        {
            failures.Add($"{key}: releaseMaturity='{releaseMaturity}' expected 'ga'");
        }

        if (TryGetInt(capability, "entryCount") <= 0 || GetImplementedCount(capability) <= 0)
        {
            failures.Add($"{key}: GA capability must have entryCount > 0 and maturity.implemented > 0");
        }

        if (!capability.TryGetProperty("manifestBindings", out var bindings) || bindings.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var binding in bindings.EnumerateArray())
        {
            var manifestId = TryGetString(binding, "manifestId");
            if (string.Equals(TryGetString(binding, "implementationStatus"), "known-gap", StringComparison.Ordinal))
            {
                failures.Add($"{key}: GA capability has known-gap manifest binding '{manifestId}'");
            }

            if (string.Equals(TryGetString(binding, "resolution"), "direct", StringComparison.Ordinal)
                && (TryGetBool(binding, "optInRequired")
                    || !string.Equals(TryGetString(binding, "registryMaturity"), "implemented", StringComparison.Ordinal)))
            {
                failures.Add($"{key}: direct manifest binding '{manifestId}' is not default-on GA");
            }
        }
    }

    private static void ValidateGaCertificationAndCounts(JsonElement capability, List<string> failures)
    {
        var key = capability.GetProperty("key").GetString()!;
        var proving = TryGetInt(capability, "provingTestCount");
        if (proving < MinProvingTests)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{key}: provingTestCount={proving} below floor {MinProvingTests}"));
        }

        var security = TryGetInt(capability, "securityTestCount");
        if (security < MinSecurityTests)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{key}: securityTestCount={security} below floor {MinSecurityTests}"));
        }

        if (!capability.TryGetProperty("certification", out var cert) || cert.ValueKind != JsonValueKind.Object)
        {
            failures.Add($"{key}: missing certification projection");
            return;
        }

        if (!TryGetBool(cert, "required"))
        {
            failures.Add($"{key}: GA capability must declare certification.required=true");
        }

        var status = TryGetString(cert, "status");
        if (!string.Equals(status, "verified", StringComparison.Ordinal))
        {
            failures.Add($"{key}: certification.status='{status}' expected 'verified'");
        }

        if (cert.TryGetProperty("missingCells", out var missing)
            && missing.ValueKind == JsonValueKind.Array
            && missing.GetArrayLength() > 0)
        {
            failures.Add($"{key}: unresolved certification.missingCells");
        }
    }

    private static void ValidateGaCiteAndParity(JsonElement capability, List<string> failures)
    {
        var key = capability.GetProperty("key").GetString()!;
        var citeBySuite = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (capability.TryGetProperty("cite", out var cite) && cite.ValueKind == JsonValueKind.Array)
        {
            foreach (var suite in cite.EnumerateArray())
            {
                if (TryGetString(suite, "suite") is { } suiteName)
                {
                    citeBySuite[suiteName] = suite;
                }
            }
        }

        if (CapabilityToCiteSuites.TryGetValue(key, out var expectedSuites))
        {
            foreach (var suiteName in expectedSuites)
            {
                if (!citeBySuite.TryGetValue(suiteName, out var suite))
                {
                    failures.Add($"{key}: required CITE suite '{suiteName}' is missing");
                    continue;
                }

                var total = TryGetInt(suite, "total");
                var passed = TryGetInt(suite, "passed");
                var passRate = suite.TryGetProperty("passRate", out var rate) && rate.ValueKind == JsonValueKind.Number
                    ? rate.GetDouble()
                    : 0d;
                if (total <= 0 || passed < total || passRate < 100d)
                {
                    failures.Add(string.Create(CultureInfo.InvariantCulture, $"{key}: CITE suite {suiteName} at {passRate}% (<100%)"));
                }
            }
        }

        ValidateParityRows(key, capability, failures);
    }

    private static void ValidateParityRows(string key, JsonElement capability, List<string> failures)
    {
        if (capability.TryGetProperty("certification", out var cert)
            && cert.TryGetProperty("axes", out var axes)
            && axes.TryGetProperty("parity", out var parityAxis))
        {
            if (parityAxis.TryGetProperty("missingServices", out var missing) && missing.ValueKind == JsonValueKind.Array)
            {
                foreach (var service in missing.EnumerateArray())
                {
                    failures.Add($"{key}: required GeoServices parity service '{service.GetString()}' is missing");
                }
            }
        }

        if (!capability.TryGetProperty("parity", out var parity) || parity.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var row in parity.EnumerateArray())
        {
            var value = TryGetString(row, "parity");
            if (value is null || !ValidGaParityValues.Contains(value))
            {
                failures.Add($"{key}: parity service '{TryGetString(row, "serviceId")}' has invalid parity '{value}'");
            }
        }
    }

    private static void ValidateGaInterop(JsonElement capability, JsonElement freshnessMeta, List<string> failures)
    {
        if (!capability.TryGetProperty("interop", out var interop) || interop.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var key = capability.GetProperty("key").GetString()!;
        var maxAge = freshnessMeta.ValueKind == JsonValueKind.Object && TryGetInt(freshnessMeta, "maxAgeDays") > 0
            ? TryGetInt(freshnessMeta, "maxAgeDays")
            : DefaultFreshnessMaxAgeDays;
        var hasRequired = false;

        foreach (var row in interop.EnumerateArray())
        {
            var stateError = ValidateInteropRowState(key, row);
            if (stateError is not null)
            {
                failures.Add(stateError);
            }

            if (!TryGetBool(row, "required"))
            {
                continue;
            }

            hasRequired = true;
            var requiredError = ValidateRequiredInteropRow(key, row, maxAge);
            if (requiredError is not null)
            {
                failures.Add(requiredError);
            }
        }

        var anchor = freshnessMeta.ValueKind == JsonValueKind.Object ? TryGetString(freshnessMeta, "anchor") : null;
        if (hasRequired && string.IsNullOrWhiteSpace(anchor))
        {
            failures.Add($"{key}: required interop evidence has no evidenceFreshness.anchor");
        }
    }

    private static string? ValidateInteropRowState(string key, JsonElement row)
    {
        var hasFreshness = row.TryGetProperty("freshness", out var freshness) && freshness.ValueKind == JsonValueKind.Object;
        var state = hasFreshness ? TryGetString(freshness, "state") : null;
        if (state is not null && ValidFreshnessStates.Contains(state))
        {
            return null;
        }

        var pair = $"{TryGetString(row, "clientLane")}/{TryGetString(row, "protocol")}";
        return $"{key}: interop cell {pair} has invalid freshness state '{state}'";
    }

    private static string? ValidateRequiredInteropRow(string key, JsonElement row, int maxAge)
    {
        var hasFreshness = row.TryGetProperty("freshness", out var freshness) && freshness.ValueKind == JsonValueKind.Object;
        var state = hasFreshness ? TryGetString(freshness, "state") : null;
        var age = hasFreshness && freshness.TryGetProperty("ageDays", out var ageElement) && ageElement.ValueKind == JsonValueKind.Number
            ? ageElement.GetInt32()
            : -1;
        var runDate = hasFreshness ? TryGetString(freshness, "runDate") : null;
        if (string.Equals(state, "fresh", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(runDate)
            && age >= 0
            && age <= maxAge)
        {
            return null;
        }

        var pair = $"{TryGetString(row, "clientLane")}/{TryGetString(row, "protocol")}";
        return $"{key}: required interop cell {pair} is '{state}' (ageDays={age})";
    }

    private static void AssertMutationFails(JsonObject baseline, Action<JsonObject> mutate, string expectedFragment)
    {
        var copy = baseline.DeepClone().AsObject();
        mutate(copy);
        using var document = JsonDocument.Parse(copy.ToJsonString());
        var failures = ValidateMatrix(document.RootElement);
        failures.Should().Contain(failure => failure.Contains(expectedFragment, StringComparison.Ordinal));
    }

    private static JsonObject FindCapability(JsonObject root, string key)
        => root["capabilities"]!.AsArray()
            .Select(static node => node!.AsObject())
            .Single(item => string.Equals(item["key"]!.GetValue<string>(), key, StringComparison.Ordinal));

    private static bool IsNonGaStatus(JsonElement capability)
        => TryGetString(capability, "status") is { } value && NonGaStatuses.Contains(value);

    private static int GetImplementedCount(JsonElement capability)
        => capability.TryGetProperty("maturity", out var maturity)
            && maturity.ValueKind == JsonValueKind.Object
            && maturity.TryGetProperty("implemented", out var tier)
            && tier.ValueKind == JsonValueKind.Number
            ? tier.GetInt32()
            : 0;

    private static string? TryGetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int TryGetInt(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    private static bool TryGetBool(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static string MatrixPath()
        => Path.Join(ArchitectureTestHelpers.ResolveRepositoryRoot(), "docs", "gis", "data", "capability-matrix.v1.json");

    private static List<JsonElement> LoadAdvertisedGaKeys(JsonElement root)
    {
        var advertised = new List<JsonElement>();
        foreach (var capability in root.GetProperty("capabilities").EnumerateArray())
        {
            if (capability.TryGetProperty("noSurface", out var noSurface)
                && noSurface.ValueKind is not (JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined)
                && !(noSurface.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(noSurface.GetString())))
            {
                continue;
            }

            if (GetImplementedCount(capability) > 0
                || string.Equals(TryGetString(capability, "releaseMaturity"), "ga", StringComparison.Ordinal))
            {
                advertised.Add(capability.Clone());
            }
        }

        return advertised;
    }
}
