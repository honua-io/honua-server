// Copyright 2025 Honua Authors
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class DocumentationMatrixDriftTests
{
    private static readonly Regex RouteParameterPattern = new(@"\{[^}]+\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MatrixIdPattern = new(@"^\| (?<id>(?:CERT|JS|EL|DSK|CLI|BI|NB)-[A-Z0-9-]*\d) \|", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    [ArchitectureTest]
    public void GeocodeServerMatrix_ImplementedParametersMatchCode()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var servedRoutes = ReadFeatureCatalogRoutes(root)
            .Where(route => route.Contains("/rest/services/geocodeserver", StringComparison.Ordinal) ||
                            route.Contains("/rest/services/{}/geocodeserver", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        servedRoutes.Should().NotBeEmpty("GeocodeServer routes must remain in feature-catalog.json");

        var handler = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "src", "Honua.Server", "Features", "Geocoding", "GeocodingHandler.cs"));
        var implementedParameters = new[]
        {
            "singleLine", "maxLocations", "outSR", "countryCode", "countryCodes", "searchExtent", "magicKey", "category",
            "outFields", "location", "distance", "featureTypes", "langCode", "maxSuggestions", "addresses",
        };
        foreach (var parameter in implementedParameters)
        {
            handler.Should().Contain($"GetValue(values, \"{parameter}\")", $"GeocodeServer supports {parameter}");
        }

        foreach (var parameter in new[] { "matchOutOfRange", "forStorage", "sourceCountry" })
        {
            handler.Should().NotContain($"GetValue(values, \"{parameter}\")", $"GeocodeServer does not implement {parameter}");
        }
    }

    [ArchitectureTest]
    public void ClientCertificationMatrix_JsonAndPublishedMarkdownMatch()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        using var source = ReadJson(root, "docs", "gis", "data", "client-certification-matrix.v1.json");
        var declaredIds = source.RootElement.GetProperty("testCases").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var markdown = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "docs", "gis", "CROSS_CLIENT_CERTIFICATION_MATRIX.md"));
        var documentedIds = MatrixIdPattern.Matches(markdown).Select(match => match.Groups["id"].Value).ToHashSet(StringComparer.Ordinal);
        declaredIds.Should().BeEquivalentTo(documentedIds, "the JSON vocabulary and published matrix must define the same IDs");
    }

    [ArchitectureTest]
    public void ClientCertificationRoster_HasCoherentTiersStatusesAndFixturePolicy()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        using var source = ReadJson(root, "docs", "gis", "data", "client-certification-matrix.v1.json");
        var document = source.RootElement;

        var active = document.GetProperty("lanes").EnumerateArray().ToArray();
        var activeIds = active
            .Select(item => item.GetProperty("id").GetString()!)
            .ToHashSet(StringComparer.Ordinal);
        var planned = document.GetProperty("plannedLanes").EnumerateArray().ToArray();
        var plannedIds = planned.Select(item => item.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal);
        var exclusions = document.GetProperty("exclusions").EnumerateArray().ToArray();
        var exclusionIds = exclusions
            .Select(item => item.GetProperty("id").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        activeIds.Should().NotIntersectWith(plannedIds, "a client cannot be active and planned simultaneously");
        activeIds.Should().NotIntersectWith(exclusionIds, "an active client cannot also be excluded");
        plannedIds.Should().NotIntersectWith(exclusionIds, "a planned client cannot also be excluded");
        activeIds.Count.Should().Be(active.Length, "active lane ids are stable unique identities");
        plannedIds.Count.Should().Be(planned.Length, "planned lane ids are stable unique identities");
        exclusionIds.Count.Should().Be(exclusions.Length, "exclusion ids are stable unique identities");

        foreach (var lane in document.GetProperty("lanes").EnumerateArray())
        {
            lane.GetProperty("requiredTier").GetString().Should().BeOneOf("nightly", "release");
        }

        foreach (var lane in planned)
        {
            lane.GetProperty("protocols").GetArrayLength().Should().BeGreaterThan(0);
            lane.GetProperty("requiredTier").GetString().Should().BeOneOf("nightly", "release");
            lane.GetProperty("licensed").ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
            lane.GetProperty("issue").GetString().Should().StartWith("https://github.com/honua-io/");
        }

        var tiers = document.GetProperty("executionTiers");
        tiers.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("pr", "nightly", "release");
        tiers.GetProperty("pr").GetProperty("blocks").GetBoolean().Should().BeTrue();
        tiers.GetProperty("nightly").GetProperty("missingEvidence").GetString().Should().Be("fail");
        tiers.GetProperty("release").GetProperty("missingEvidence").GetString().Should().Be("fail");

        var fixturePolicy = document.GetProperty("fixturePolicy");
        // The bounded 2026.1 fixture/config/auth contract is frozen, so the policy is not
        // "migration-required". The manifest it points at is content-addressed and
        // CanonicalFixtureManifestTests proves every digest recomputes from the real files.
        fixturePolicy.GetProperty("status").GetString().Should().Be("frozen-2026.1");
        fixturePolicy.GetProperty("manifest").GetString().Should().Be("docs/gis/data/client-certification-fixture.v1.json");
        fixturePolicy.GetProperty("requiredReceiptFields").EnumerateArray()
            .Select(value => value.GetString()).Should().BeEquivalentTo("fixture_revision", "server_config_revision");
        fixturePolicy.GetProperty("exceptions").EnumerateArray()
            .Select(item => item.GetProperty("laneFamily").GetString()).Should().Contain("ogc-cite");
    }

    [ArchitectureTest]
    public void ClientCertificationMatrix_FixturePolicy_MatchesFixtureManifest()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        using var matrix = ReadJson(root, "docs", "gis", "data", "client-certification-matrix.v1.json");
        using var fixture = ReadJson(root, "docs", "gis", "data", "client-certification-fixture.v1.json");
        var fixturePolicy = matrix.RootElement.GetProperty("fixturePolicy");
        var fixtureDoc = fixture.RootElement;

        foreach (var revision in new[] { "fixtureRevision", "serverConfigRevision", "authPolicyRevision" })
        {
            fixturePolicy.GetProperty(revision).GetString().Should().Be(
                fixtureDoc.GetProperty(revision).GetString(),
                $"fixturePolicy.{revision} must match client-certification-fixture.v1.json");
        }

        fixturePolicy.GetProperty("currentInputs").EnumerateArray().Select(value => value.GetString())
            .Should().Equal(
                fixtureDoc.GetProperty("inputs").EnumerateArray().Select(item => item.GetProperty("path").GetString()),
                "fixturePolicy.currentInputs must match client-certification-fixture.v1.json inputs");
    }

    private static HashSet<string> ReadFeatureCatalogRoutes(string root)
    {
        using var catalog = ReadJson(root, "docs", "gis", "data", "feature-catalog.json");
        return catalog.RootElement.GetProperty("entries").EnumerateArray()
            .Select(entry => NormalizeRouteClaim($"{entry.GetProperty("method").GetString()} {entry.GetProperty("route").GetString()}"))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string NormalizeRouteClaim(string claim)
    {
        var queryIndex = claim.IndexOf('?');
        var withoutQuery = queryIndex >= 0 ? claim[..queryIndex] : claim;
        return RouteParameterPattern.Replace(withoutQuery, "{}").TrimEnd('/').ToLowerInvariant();
    }

    private static JsonDocument ReadJson(string root, params string[] relativeSegments)
        => JsonDocument.Parse(File.ReadAllText(ArchitectureTestHelpers.CombinePath([root, .. relativeSegments])));
}
