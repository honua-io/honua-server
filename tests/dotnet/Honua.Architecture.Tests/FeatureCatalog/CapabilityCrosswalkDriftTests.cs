// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Xunit;

namespace Honua.Architecture.Tests.FeatureCatalog;

[Trait("Category", "Architecture")]
public sealed class CapabilityCrosswalkDriftTests
{
    private static readonly string[] GeoServicesAssessHardLockInKeys = ["utility-network", "parcel-fabric", "lrs"];

    [ArchitectureTest]
    public void EveryGsrAssessCrosswalkRow_ResolvesToACanonicalCapability()
    {
        var document = LoadCapabilityKeys();
        var canonicalKeys = CapabilityKeyCatalog.All.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        canonicalKeys.Should().NotBeEmpty("CapabilityKeyCatalog must declare canonical capability keys");
        document.Crosswalks.GeoservicesAssess.Should().NotBeEmpty("geoservicesAssess crosswalk must contain rows");

        var unknown = document.Crosswalks.GeoservicesAssess
            .Where(row => !canonicalKeys.Contains(row.Capability))
            .Select(row => $"{row.AssessKey} -> {row.Capability}")
            .ToArray();

        unknown.Should().BeEmpty("every geoservicesAssess crosswalk row must map to a capability key that exists in CapabilityKeyCatalog.All.");
    }

    [ArchitectureTest]
    public void EveryInteropCrosswalkRow_ResolvesToACanonicalCapability()
    {
        var document = LoadCapabilityKeys();
        var canonicalKeys = CapabilityKeyCatalog.All.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        canonicalKeys.Should().NotBeEmpty("CapabilityKeyCatalog must declare canonical capability keys");
        document.Crosswalks.Interop.Should().NotBeEmpty("interop crosswalk must contain rows");

        var unknown = document.Crosswalks.Interop
            .Where(row => !canonicalKeys.Contains(row.Capability))
            .Select(row => $"{row.ClientLane}/{row.Protocol} -> {row.Capability}")
            .ToArray();

        unknown.Should().BeEmpty("every interop crosswalk row must map to a capability key that exists in CapabilityKeyCatalog.All.");
    }

    [ArchitectureTest]
    public void EveryGeoservicesCompatMatrixCrosswalkRow_ResolvesToACanonicalCapability()
    {
        var document = LoadCapabilityKeys();
        var canonicalKeys = CapabilityKeyCatalog.All.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        canonicalKeys.Should().NotBeEmpty("CapabilityKeyCatalog must declare canonical capability keys");
        document.Crosswalks.GeoservicesCompatMatrix.Should().NotBeEmpty("geoservicesCompatMatrix crosswalk must contain rows");

        var unknown = document.Crosswalks.GeoservicesCompatMatrix
            .Where(row => !canonicalKeys.Contains(row.Capability))
            .Select(row => $"{row.ServiceId} -> {row.Capability}")
            .ToArray();

        unknown.Should().BeEmpty("every geoservicesCompatMatrix crosswalk row must map to a capability key that exists in CapabilityKeyCatalog.All.");
    }

    [ArchitectureTest]
    public void EveryGeobenchCrosswalkRow_ResolvesToACanonicalCapability()
    {
        var document = LoadCapabilityKeys();
        var canonicalKeys = CapabilityKeyCatalog.All.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        canonicalKeys.Should().NotBeEmpty("CapabilityKeyCatalog must declare canonical capability keys");
        document.Crosswalks.Geobench.Should().NotBeEmpty("geobench crosswalk must contain rows");

        var unknown = document.Crosswalks.Geobench
            .Where(row => !canonicalKeys.Contains(row.Capability))
            .Select(row => $"{row.Scenario} -> {row.Capability}")
            .ToArray();

        unknown.Should().BeEmpty("every geobench crosswalk row must map to a capability key that exists in CapabilityKeyCatalog.All.");
    }

    [ArchitectureTest]
    public void GeoServicesCompatMatrixServiceIds_AreCoveredByTheParityIndex()
    {
        // Every geoservices-rest-parity.json service id the crosswalk claims
        // must actually exist in the parity index -- catches a stale crosswalk
        // row after a parity-index rename.
        var document = LoadCapabilityKeys();
        var parityServiceIds = LoadParityServiceIds();
        parityServiceIds.Should().NotBeEmpty("geoservices-rest-parity.json must contain service ids");
        document.Crosswalks.GeoservicesCompatMatrix.Should().NotBeEmpty("geoservicesCompatMatrix crosswalk must contain rows");

        var unknown = document.Crosswalks.GeoservicesCompatMatrix
            .Select(row => row.ServiceId)
            .Where(serviceId => !parityServiceIds.Contains(serviceId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        unknown.Should().BeEmpty(
            "every geoservicesCompatMatrix crosswalk row's serviceId must exist in "
            + "docs/gis/data/geoservices-rest-parity.json's services[].id.");
    }

    [ArchitectureTest]
    public void EveryGsrAssessHardLockInKey_IsInTheNoGoAllowlist_NotTheMappedCrosswalk()
    {
        var document = LoadCapabilityKeys();
        var noGoAllowlist = LoadNoGoAllowlist();

        var mappedAssessKeys = document.Crosswalks.GeoservicesAssess
            .Select(row => row.AssessKey)
            .ToHashSet(StringComparer.Ordinal);
        var noGoKeys = noGoAllowlist.NotSupported
            .Where(entry => string.Equals(entry.Source, "esri-assess", StringComparison.Ordinal))
            .Select(entry => entry.Key)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var hardLockInKey in GeoServicesAssessHardLockInKeys)
        {
            mappedAssessKeys.Should().NotContain(
                hardLockInKey,
                "'{0}' is a honua-esri-assess hard Esri lock-in and must never be silently "
                + "mapped to a capability in the geoservicesAssess crosswalk — it belongs only in "
                + "capability-no-go-allowlist.v1.json.",
                hardLockInKey);

            noGoKeys.Should().Contain(
                hardLockInKey,
                "'{0}' is a honua-esri-assess hard Esri lock-in and must have an explicit "
                + "not-supported marker in capability-no-go-allowlist.v1.json.",
                hardLockInKey);
        }
    }

    [ArchitectureTest]
    public void NoGoAllowlist_EveryEntryHasAMarkerAndBoundary()
    {
        var noGoAllowlist = LoadNoGoAllowlist();
        noGoAllowlist.NotSupported.Should().NotBeEmpty("capability-no-go-allowlist.v1.json must contain entries");

        foreach (var entry in noGoAllowlist.NotSupported)
        {
            entry.Marker.Should().Be("not-supported");
            entry.Boundary.Should().NotBeNullOrWhiteSpace();
            entry.Source.Should().NotBeNullOrWhiteSpace();
            entry.Key.Should().NotBeNullOrWhiteSpace();
        }
    }

    private static CapabilityKeysDocument LoadCapabilityKeys()
        => CapabilityKeyDriftTests.LoadCommittedCapabilityKeysDocument();

    private static HashSet<string> LoadParityServiceIds()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var path = ArchitectureTestHelpers.CombinePath(repoRoot, "docs", "gis", "data", "geoservices-rest-parity.json");

        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);

        return document.RootElement.GetProperty("services")
            .EnumerateArray()
            .Select(service => service.GetProperty("id").GetString() ?? string.Empty)
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static CapabilityNoGoAllowlistDocument LoadNoGoAllowlist()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var path = ArchitectureTestHelpers.CombinePath(repoRoot, "docs", "gis", "data", "capability-no-go-allowlist.v1.json");

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, CapabilityNoGoAllowlistJsonContext.Default.CapabilityNoGoAllowlistDocument)
            ?? throw new InvalidOperationException("Unable to deserialize capability-no-go-allowlist.v1.json.");
    }
}

internal sealed class CapabilityNoGoAllowlistDocument
{
    public string SchemaVersion { get; init; } = string.Empty;

    public NoGoAllowlistEntry[] NotSupported { get; init; } = [];
}

internal sealed class NoGoAllowlistEntry
{
    public string Source { get; init; } = string.Empty;

    public string Key { get; init; } = string.Empty;

    public string Marker { get; init; } = string.Empty;

    public string Boundary { get; init; } = string.Empty;

    public string Reference { get; init; } = string.Empty;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CapabilityNoGoAllowlistDocument))]
internal sealed partial class CapabilityNoGoAllowlistJsonContext : JsonSerializerContext
{
}
