// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Server;
using Xunit;

namespace Honua.Architecture.Tests.FeatureCatalog;

[Trait("Category", "Architecture")]
public sealed class FeatureCatalogDriftTests
{
    private static readonly Lazy<FeatureCatalog> FreshCatalog = new(FeatureCatalogGenerator.Generate);

    [ArchitectureTest]
    public void EveryEndpointRegistryRoute_HasACatalogEntry()
    {
        var catalog = LoadCommittedCatalog();
        var cataloged = catalog.Entries
            .Select(entry => EndpointKey.Format(entry.Method, entry.Route))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = EndpointRegistry.All
            .Select(endpoint => EndpointKey.Format(endpoint.Method, endpoint.Path))
            .Where(key => !cataloged.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();

        missing.Should().BeEmpty(
            "every shipped endpoint in EndpointRegistry.All must have a feature-catalog entry; "
            + "regenerate with scripts/ci/generate-feature-catalog.sh after adding a route.");
    }

    [ArchitectureTest]
    public void EveryCatalogEntry_ResolvesToARegisteredRoute()
    {
        var catalog = LoadCommittedCatalog();
        var registered = EndpointRegistry.All
            .Select(endpoint => EndpointKey.Format(endpoint.Method, endpoint.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orphans = catalog.Entries
            .Select(entry => EndpointKey.Format(entry.Method, entry.Route))
            .Where(key => !registered.Contains(key))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();

        orphans.Should().BeEmpty(
            "every feature-catalog entry must resolve to a route registered in EndpointRegistry.All; "
            + "a stale entry indicates a hand-edit or a removed endpoint.");
    }

    [ArchitectureTest]
    public void EveryCatalogEntry_HasAtLeastOneProvingTest()
    {
        var catalog = LoadCommittedCatalog();

        var unproven = catalog.Entries
            .Where(entry => entry.ProvingTests.Length == 0)
            .Select(entry => EndpointKey.Format(entry.Method, entry.Route))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();

        unproven.Should().BeEmpty(
            "every implemented feature-catalog entry must be backed by at least one "
            + "[Endpoint]-attributed integration test (the capability→proving-test link); "
            + "an entry without a proving test means the API surface coverage gate would also fail.");
    }

    [ArchitectureTest]
    public void EveryCatalogEntry_CarriesAnExplainedMaturityTier()
    {
        var catalog = LoadCommittedCatalog();

        catalog.SchemaVersion.Should().Be(FeatureCatalogGenerator.SchemaVersion);
        catalog.Entries.Should().NotBeEmpty();
        catalog.Entries.Select(entry => entry.Id)
            .Should().OnlyHaveUniqueItems("the catalog id is the canonical per-entry key");

        // T10: the built-experimental route groups are flipped to the
        // `experimental` tier; every other test-backed route stays `implemented` —
        // UNLESS a reviewed capability-maturity-overrides.v1.json row demotes it.
        // Any other tier is unexplained and fails here.
        var overriddenCapabilities = CapabilityMaturityOverrides.Load().Overrides
            .ToDictionary(row => row.Capability, row => row.Maturity, StringComparer.Ordinal);

        var unexplained = catalog.Entries
            .Where(entry => entry.Maturity != FeatureCatalogGenerator.MaturityImplemented
                && entry.Maturity != FeatureCatalogGenerator.MaturityExperimental
                && entry.Maturity != FeatureCatalogGenerator.MaturityPreview)
            .Where(entry => !(overriddenCapabilities.TryGetValue(entry.Capability, out var demoted)
                && string.Equals(demoted, entry.Maturity, StringComparison.Ordinal)))
            .Select(entry => $"{EndpointKey.Format(entry.Method, entry.Route)} -> {entry.Maturity}")
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        unexplained.Should().BeEmpty(
            "the catalog projects implemented (in-release) or experimental (built-experimental, "
            + "gated-off) test-backed routes, plus whatever tier a reviewed "
            + "capability-maturity-overrides.v1.json row demotes a capability to.");
    }

    [ArchitectureTest]
    public void ExperimentalEntries_AreExactlyTheGatedRouteGroups()
    {
        var catalog = LoadCommittedCatalog();

        // The catalog `experimental` tier must be exactly the routes the T5
        // endpoint gate 404s (the WithCapabilityGate route groups), no more and no
        // less — the route → descriptor map is the single source both project from.
        // A capability carrying a reviewed capability-maturity-overrides.v1.json row
        // is re-derived the same way the generator does: the LOWER
        // of the gate-derived tier and the override tier, so an override can shift an
        // entry off `implemented` but can never move a gated route ONTO it.
        var overrides = CapabilityMaturityOverrides.Load();

        foreach (var entry in catalog.Entries)
        {
            var gatedDescriptorId = FeatureCatalogGenerator.ResolveDescriptorIdForRoute(entry.Route);
            var descriptor = gatedDescriptorId is null ? null : new CapabilityRegistry().Find(gatedDescriptorId);
            var gateTier = descriptor?.Maturity switch
            {
                CapabilityMaturity.Internal => "internal",
                CapabilityMaturity.Experimental => FeatureCatalogGenerator.MaturityExperimental,
                CapabilityMaturity.Preview => FeatureCatalogGenerator.MaturityPreview,
                _ => FeatureCatalogGenerator.MaturityImplemented,
            };
            var expected = overrides.ResolveEffective(entry.Capability, gateTier);

            if (string.Equals(expected, gateTier, StringComparison.Ordinal))
            {
                entry.Maturity.Should().Be(
                    gateTier,
                    gatedDescriptorId is null
                        ? "the in-release route {0} {1} is not part of a flipped experimental group and carries no maturity override"
                        : "the built-experimental route {0} {1} is gated by {2}",
                    entry.Method,
                    entry.Route,
                    gatedDescriptorId);
            }
            else
            {
                entry.Maturity.Should().Be(
                    expected,
                    "the route {0} {1} is demoted to '{2}' by a reviewed capability-maturity-overrides.v1.json "
                    + "row for capability '{3}'",
                    entry.Method,
                    entry.Route,
                    expected,
                    entry.Capability);
            }
        }

        // Sanity: at least one experimental entry exists for every flipped family so
        // a regression that silently stopped projecting `experimental` fails here.
        var experimentalRoutes = catalog.Entries
            .Where(entry => entry.Maturity == FeatureCatalogGenerator.MaturityExperimental)
            .Select(entry => entry.Route)
            .ToArray();

        // /api/v1/temporal/* is GA and intentionally remains absent from this set.
        // /api/v1/admin/alerts/* is opt-in Preview and is therefore not part of the default
        // advertised surface even though its maturity is preview rather than experimental.
        // /api/v1/admin/security/client-certificates/* is experimental, so it IS a flipped
        // experimental route group.
        experimentalRoutes.Should().Contain(route => route.StartsWith("/api/v1/admin/security/client-certificates", StringComparison.OrdinalIgnoreCase));
        // /api/v1/admin/services/{serviceId}/replicas* is not part of the FeatureServer sync
        // route family; the gated FeatureServer routes are covered by the preview set below.
        // The feature-stream routes are opt-in Experimental.
        experimentalRoutes.Should().Contain(route => route.StartsWith("/api/v1/streaming/features", StringComparison.OrdinalIgnoreCase));
        experimentalRoutes.Should().Contain(route => route.StartsWith("/api/v1/admin/streaming/features", StringComparison.OrdinalIgnoreCase));
        // Branch versioning (VMS REST surface) is gated Preview.

        var previewRoutes = catalog.Entries
            .Where(entry => entry.Maturity == FeatureCatalogGenerator.MaturityPreview)
            .Select(entry => entry.Route)
            .ToArray();
        previewRoutes.Should().Contain(route => route.StartsWith("/api/v1/admin/alerts", StringComparison.OrdinalIgnoreCase));
        // /sta/v1.1 is GA (promoted out of preview) and intentionally remains absent from previewRoutes.
        previewRoutes.Should().NotContain(route => route.StartsWith("/sta/v1.1", StringComparison.OrdinalIgnoreCase));
        experimentalRoutes.Should().Contain(route => route.Contains("/VersionManagementServer", StringComparison.OrdinalIgnoreCase));
    }

    [ArchitectureTest]
    public void GatedProductionRouteFamilies_AreProjectedAsNonGa()
    {
        FeatureCatalogGenerator.ResolveDescriptorIdForRoute("/api/v1/admin/alerts/rules")
            .Should().Be("alerts.geofence");
        FeatureCatalogGenerator.ResolveDescriptorIdForRoute(
                "/rest/services/{serviceId}/FeatureServer/createReplica")
            .Should().Be("sync.offline");
        FeatureCatalogGenerator.ResolveDescriptorIdForRoute("/api/v1/admin/scenes/ingest/citygml")
            .Should().Be("scene.bim-ingest");
        FeatureCatalogGenerator.ResolveDescriptorIdForRoute("/scenes/{sceneId}/tileset.json")
            .Should().Be("serve.3d-tiles-scene");
        FeatureCatalogGenerator.ResolveDescriptorIdForRoute("/rest/services/{sceneId}/SceneServer")
            .Should().Be("serve.i3s-scene");
        FeatureCatalogGenerator.ResolveDescriptorIdForRoute("/scenes/{sceneId}/SceneServer/layers/{layerId:int}")
            .Should().Be("serve.i3s-scene");
    }

    [ArchitectureTest]
    public void CustomerAlertingRoutes_RemainPreviewWithoutGaReceipts()
    {
        var alerting = LoadCommittedCatalog().Entries
            .Where(entry => entry.Route.StartsWith("/api/v1/admin/alerts/", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        alerting.Should().NotBeEmpty();
        alerting.Should().OnlyContain(entry => entry.Maturity == FeatureCatalogGenerator.MaturityPreview,
            "the 2026-09-04 operator ruling keeps every customer-alerting route Preview; "
            + "qualification tests do not replace a reviewed GA promotion with receipts");
    }

    [ArchitectureTest]
    public void WpsRoutes_AreCataloguedUnderServeWps()
    {
        var wps = LoadCommittedCatalog().Entries
            .Where(entry => entry.Route.Equals("/wps", StringComparison.OrdinalIgnoreCase)
                || entry.Route.StartsWith("/wps/", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        wps.Should().NotBeEmpty("the served WPS 2.0 routes must be projected into feature-catalog.json");
        wps.Should().Contain(entry => entry.Method == "GET" && entry.Route == "/wps");
        wps.Should().Contain(entry => entry.Method == "POST" && entry.Route == "/wps");
        wps.Should().OnlyContain(
            entry => entry.Capability == "serve.wps" && entry.Family != "uncategorized",
            "every /wps route must join the serve.wps capability instead of an uncategorized family");
    }

    [ArchitectureTest]
    public void GeneratedCatalog_SessionStreamingAndDownloadRoutes_CarryTheirOwningCapability()
    {
        AssertGeneratedCapabilities(new()
        {
            ["GET /api/v1/auth/session"] = "identity.oidc",
            ["GET /api/v1/admin/streaming/features/sessions"] = "streaming.feature-subscriptions",
            ["DELETE /api/v1/admin/streaming/features/sessions/{sessionId}"] = "streaming.feature-subscriptions",
            ["POST /api/v1/admin/streaming/conformance/reset"] = "streaming.feature-subscriptions",
            ["GET /api/v1/attachments/downloads/{token}"] = "serve.geoservices-featureserver",
        });

        FreshCatalog.Value.Entries
            .Single(entry => entry.Route == "/api/v1/admin/streaming/conformance/reset")
            .Maturity.Should().Be(FeatureCatalogGenerator.MaturityExperimental);
    }

    [ArchitectureTest]
    public void GeneratedCatalog_OgcFeaturesAnalyticsRoutes_CarryTheirEnforcedEntitlement()
    {
        const string collection = "POST /ogc/features/collections/{collectionId}";
        AssertGeneratedCapabilities(new()
        {
            [collection + "/buffer-aggregate"] = "analytics.buffer-aggregate",
            [collection + "/clusters"] = "analytics.clustering",
            [collection + "/density"] = "analytics.density",
            [collection + "/spatial-join"] = "analytics.spatial-join",
        });
    }

    [ArchitectureTest]
    public void GeneratedCatalog_AliasOfAnotherStandard_KeepsTheCapabilityThatHostsIt()
    {
        const string service = "GET /rest/services/{serviceId}";
        AssertGeneratedCapabilities(new()
        {
            [service + "/MapServer/WMS"] = "serve.geoservices-mapserver",
            [service + "/MapServer/WMTS"] = "serve.geoservices-mapserver",
            [service + "/MapServer/WMTS/{**restPath}"] = "serve.geoservices-mapserver",
            [service + "/ImageServer/WCS"] = "serve.geoservices-imageserver",
            ["GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt"] = "analytics.h3",
        });
    }

    [ArchitectureTest]
    public void EveryEntrySecurityTests_AreSubsetOfProvingTests_AndExcludePermissiveNameMatches()
    {
        var entries = LoadCommittedCatalog().Entries;
        foreach (var entry in entries)
        {
            entry.SecurityTests.Should().OnlyHaveUniqueItems($"{entry.Id} must not duplicate security_tests");
            entry.SecurityTests.Should().BeInAscendingOrder(StringComparer.Ordinal, $"{entry.Id} security_tests must be sorted");
            entry.SecurityTests.Should().BeSubsetOf(entry.ProvingTests, $"{entry.Id} security_tests must be a subset of proving_tests");
        }

        var allSecurityTests = entries.SelectMany(static entry => entry.SecurityTests).ToHashSet(StringComparer.Ordinal);
        allSecurityTests.Should().NotContain(
            static test => test.Contains("ReturnsClientErrorOrUnauthorized", StringComparison.Ordinal),
            "tests whose names allow HTTP 400 do not prove an authentication or authorization refusal");
        allSecurityTests.Should().NotContain(
            static test => test.EndsWith(".Timeline_NewTraversal_IncludesNewlyCommittedRevisions", StringComparison.Ordinal),
            "timeline traversal is not a path-traversal security test");
    }

    [ArchitectureTest]
    public void CommittedCatalog_EqualsFreshlyGeneratedOutput()
    {
        var committed = File.ReadAllText(FeatureCatalogPaths.CommittedArtifactPath());
        var generated = FeatureCatalogGenerator.Serialize(FeatureCatalogGenerator.Generate());

        committed.Should().Be(
            generated,
            "the committed feature-catalog.json must equal freshly-generated output; "
            + "a difference means the catalog was hand-edited or an endpoint/test changed "
            + "without regenerating. Run scripts/ci/generate-feature-catalog.sh and commit the result.");
    }

    private static void AssertGeneratedCapabilities(Dictionary<string, string> expected)
        => FreshCatalog.Value.Entries
            .Where(entry => expected.ContainsKey(EndpointKey.Format(entry.Method, entry.Route)))
            .ToDictionary(entry => EndpointKey.Format(entry.Method, entry.Route), entry => entry.Capability)
            .Should().BeEquivalentTo(expected);

    private static FeatureCatalog LoadCommittedCatalog()
    {
        var path = FeatureCatalogPaths.CommittedArtifactPath();
        File.Exists(path).Should().BeTrue($"the committed feature catalog must exist at {FeatureCatalogPaths.RelativePath}");

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, FeatureCatalogJsonContext.Default.FeatureCatalog)
            ?? throw new InvalidOperationException("Unable to deserialize feature-catalog.json.");
    }
}
