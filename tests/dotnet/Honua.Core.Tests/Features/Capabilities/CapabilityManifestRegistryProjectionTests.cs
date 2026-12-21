// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Linq;
using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.Capabilities;

public sealed class CapabilityManifestRegistryProjectionTests
{
    private static readonly CapabilityRegistry Registry = new CapabilityRegistry();

    // The frozen manifest roster, in the exact order the manifest serializes it.
    // Mirrors CapabilityManifestService's hand-curated list; the registry-derived path
    // must reproduce this order and set.
    private static readonly string[] ExpectedManifestCapabilityIds =
    [
        "package.metadata-v2",
        "package.release-package",
        "package.gitops-manifest",
        "package.map",
        "package.app",
        "provider.redshift",
        "provider.snowflake",
        "provider.databricks",
        "temporal.filtering",
        "temporal.extent-discovery",
        "temporal.histogram",
        "temporal.time-series-tiles",
        "temporal.animation-api",
        "serve.3d-tiles-scene",
        "serve.i3s-scene",
        "serve.3d-geovolumes",
        "serve.ogc-api-edr",
        "scene.catalog",
        "scene.bim-ingest",
        "scene.pointcloud-ingest",
        "sync.offline",
        "admin.multi-tenancy",
        "realtime.feature-streams",
        "serve.sensorthings",
        "serve.geoservices-imageserver",
        "serve.wmts",
        "serve.ogc-api-coverages",
        "alerts.geofence",
        "jobs.runner",
        "ai.spec-apply",
        "ai.grounding",
        "gitops.release-manifest",
        "transport.grpc",
        "transport.grpc-web",
        "transport.native-grpc",
        "transport.mcp",
        "transport.qgis",
        "security.mtls",
        "preview.file-import",
        "query.features",
        "analysis.spatial",
        "publication.metadata-release",
        "upload.file",
        "edit.features",
        "collaboration.feature-locks",
        "collaboration.feature-locks.cross-node",
        "console.content.persistent",
        "edit.geoservices-version-tokens",
        "versioning.branch",
        "operate.status",
    ];

    private static bool IsManifestCapability(CapabilityDescriptor descriptor)
        => !descriptor.Id.StartsWith(CapabilityRegistry.McpToolIdPrefix, StringComparison.Ordinal)
            && !descriptor.Id.StartsWith(CapabilityRegistry.McpResourceIdPrefix, StringComparison.Ordinal)
            && !descriptor.Id.StartsWith(CapabilityRegistry.DataFormatIdPrefix, StringComparison.Ordinal);

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("serve.sensorthings", CapabilityMaturity.Implemented)]
    [InlineData("serve.geoservices-imageserver", CapabilityMaturity.Implemented)]
    [InlineData("serve.wmts", CapabilityMaturity.Preview)]
    [InlineData("serve.ogc-api-coverages", CapabilityMaturity.Preview)]
    public void Registry_LifecycleOnlyPreviews_RemainEnabledWithoutOptIn(string id, CapabilityMaturity expected)
    {
        // ImageServer moved Preview -> Implemented on 2026-10-24; its gating is unchanged.
        var descriptor = Registry.Find(id)!;
        descriptor.Maturity.Should().Be(expected);
        descriptor.RequiresOptIn.Should().BeFalse();
        Registry.Resolve(id, CapabilityGateContext.Default).Enabled.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Registry_ManifestDescriptors_MatchFrozenRosterInOrder()
    {
        var manifestIds = Registry.All
            .Where(IsManifestCapability)
            .Select(descriptor => descriptor.Id)
            .ToArray();

        manifestIds.Should().Equal(ExpectedManifestCapabilityIds);
    }

    // T10: the built-experimental manifest capabilities flipped to
    // Experimental. With the default (flag-off) context these resolve
    // experimental-disabled, so the registry-derived manifest omits them.
    private static readonly string[] ExperimentalManifestCapabilityIds =
    [
        "provider.redshift",
        "provider.snowflake",
        "provider.databricks",
        "serve.3d-tiles-scene",
        "serve.i3s-scene",
        "serve.3d-geovolumes",
        "scene.catalog",
        "scene.bim-ingest",
        "scene.pointcloud-ingest",
        // temporal.* is Implemented (GA), so it is not omitted.
        // sync.offline is Preview in 2026.1 and remains in the manifest projection when the
        // deployment-wide Preview gate is enabled.
        // Realtime feature streams are Experimental: they deliver from the PostgreSQL event log.
        "realtime.feature-streams",
        // alerts.geofence is Preview in 2026.1 and is projected through PreviewCapabilityIds.
        // versioning.branch (VMS REST surface) is gated Preview.
        "versioning.branch",
        // security.mtls is experimental: the always-on client-certificate scheme/RBAC layer
        // interposes on admin requests regardless of bearer-token validity.
        "security.mtls",
    ];

    private static readonly string[] PreviewManifestCapabilityIds =
    [
        "serve.ogc-api-edr",
        "admin.multi-tenancy",
        "sync.offline",
        "alerts.geofence",
        // serve.sensorthings and serve.geoservices-imageserver are GA (Implemented), so they
        // are absent here and Registry_InReleaseManifestDescriptors_StayImplemented asserts them.
        "serve.wmts",
        "serve.ogc-api-coverages",
    ];

    [Trait("Tier", "Fast")]
    [Fact]
    public void Registry_ExperimentalManifestDescriptors_AreOmittedWhenFlagOff()
    {
        // T10 flip: each built-experimental manifest descriptor is Experimental and,
        // with flags off (default), resolves experimental-disabled so the manifest
        // omits it. Customers opt in per capability via Capabilities:Experimental.
        var context = CapabilityGateContext.Default;

        foreach (var id in ExperimentalManifestCapabilityIds)
        {
            var descriptor = Registry.Find(id);
            descriptor.Should().NotBeNull($"{id} is a manifest capability");
            descriptor!.Maturity.Should().Be(CapabilityMaturity.Experimental);

            var resolution = CapabilityGateResolver.Resolve(descriptor, context);
            resolution.Enabled.Should().BeFalse($"{id} is experimental and flag-off");
            resolution.ReasonCode.Should().Be(CapabilityReasonCodes.ExperimentalDisabled);
        }
    }

    // Declared 2026.1 implementation gaps: present in the manifest roster on
    // purpose so a client can read the gap off `capabilities[]`, but never served.
    private static readonly string[] KnownGapManifestCapabilityIds =
    [
        "edit.geoservices-version-tokens",
    ];

    [Trait("Tier", "Fast")]
    [Fact]
    public void Registry_KnownGapManifestDescriptors_AreDeclaredAndAlwaysRefused()
    {
        foreach (var id in KnownGapManifestCapabilityIds)
        {
            var descriptor = Registry.Find(id);
            descriptor.Should().NotBeNull($"{id} is declared so the gap is discoverable");
            descriptor!.Maturity.Should().Be(CapabilityMaturity.Planned, $"{id} is not built in 2026.1");
            descriptor.ImplementationStatus.Should().Be(
                CapabilityImplementationStatus.KnownGap,
                $"{id} must be refused by every gate, not merely undocumented");

            // Flags on or off, a declared gap can never be turned into a served capability.
            foreach (var context in new[]
            {
                CapabilityGateContext.Default,
                new CapabilityGateContext { ExperimentalFlags = new CapabilityFlagOptions { Enabled = true } },
            })
            {
                var resolution = CapabilityGateResolver.Resolve(descriptor, context);
                resolution.Enabled.Should().BeFalse($"{id} is a declared implementation gap");
                resolution.ReasonCode.Should().Be(CapabilityReasonCodes.NotImplemented);
            }
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Registry_NonGapManifestDescriptors_AreAllServed()
    {
        // The KnownGap status is granted by maturity == Planned, so nothing else in the
        // roster may quietly acquire it.
        var gaps = KnownGapManifestCapabilityIds.ToHashSet(StringComparer.Ordinal);
        var manifestDescriptors = Registry.All.Where(IsManifestCapability).ToArray();
        manifestDescriptors.Should().NotBeEmpty();

        foreach (var descriptor in manifestDescriptors)
        {
            descriptor.ImplementationStatus.Should().Be(
                gaps.Contains(descriptor.Id)
                    ? CapabilityImplementationStatus.KnownGap
                    : CapabilityImplementationStatus.Served,
                $"{descriptor.Id}");
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Registry_InReleaseManifestDescriptors_StayImplemented_AndAreNeverOmitted()
    {
        // Every manifest descriptor NOT in the built-experimental flip set stays
        // Implemented and resolves enabled, so the in-release manifest surface is
        // unaffected by T10.
        var context = CapabilityGateContext.Default;
        var experimental = ExperimentalManifestCapabilityIds.ToHashSet(StringComparer.Ordinal);
        var preview = PreviewManifestCapabilityIds.ToHashSet(StringComparer.Ordinal);
        var gaps = KnownGapManifestCapabilityIds.ToHashSet(StringComparer.Ordinal);
        var checkedCount = 0;

        foreach (var descriptor in Registry.All.Where(IsManifestCapability))
        {
            // Declared gaps are covered by Registry_KnownGapManifestDescriptors_AreDeclaredAndAlwaysRefused,
            // which asserts the stronger property: they resolve DISABLED, always.
            if (experimental.Contains(descriptor.Id) || preview.Contains(descriptor.Id) || gaps.Contains(descriptor.Id))
            {
                continue;
            }

            checkedCount++;
            descriptor.Maturity.Should().Be(
                CapabilityMaturity.Implemented,
                $"{descriptor.Id} ships in the first release");

            var resolution = CapabilityGateResolver.Resolve(descriptor, context);
            resolution.Enabled.Should().BeTrue($"{descriptor.Id} must resolve enabled while Implemented");
            resolution.ReasonCode.Should().BeNull();
        }

        checkedCount.Should().BeGreaterThan(0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("package.metadata-v2", MetadataV2Constants.SchemaVersion)]
    [InlineData("package.release-package", MetadataV2Constants.ApiVersion)]
    [InlineData("package.gitops-manifest", MetadataV2Constants.ApiVersion)]
    [InlineData("package.map", "honua_map.v1")]
    [InlineData("package.app", "honua_app.v1")]
    public void Registry_PackageDescriptors_CarryPackageSchemaVersion(string id, string expectedSchemaVersion)
    {
        // The null seam B1 left is now populated from the package families so the
        // derived Packages.Families[] and the descriptors cannot diverge.
        var descriptor = Registry.Find(id);

        descriptor.Should().NotBeNull();
        descriptor!.Category.Should().Be("packages");
        descriptor.PackageSchemaVersion.Should().Be(expectedSchemaVersion);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Registry_NonPackageManifestDescriptors_HaveNullPackageSchemaVersion()
    {
        var checkedCount = 0;
        foreach (var descriptor in Registry.All.Where(IsManifestCapability))
        {
            if (descriptor.Category == "packages")
            {
                continue;
            }

            checkedCount++;
            descriptor.PackageSchemaVersion.Should().BeNull($"{descriptor.Id} is not a package family");
        }

        checkedCount.Should().BeGreaterThan(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GateResolver_OmitMechanism_PresentWhenImplemented_AbsentWhenExperimentalFlagOff()
    {
        // The manifest omits a descriptor exactly when the gate resolves it
        // experimental-and-flag-off. Prove the two branches the projection keys on.
        var implemented = Descriptor(CapabilityMaturity.Implemented);
        var experimental = Descriptor(CapabilityMaturity.Experimental);

        var flagsOff = CapabilityGateContext.Default;

        CapabilityGateResolver.Resolve(implemented, flagsOff).Enabled.Should().BeTrue();

        var experimentalOff = CapabilityGateResolver.Resolve(experimental, flagsOff);
        experimentalOff.Enabled.Should().BeFalse();
        experimentalOff.ReasonCode.Should().Be(CapabilityReasonCodes.ExperimentalDisabled);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GateResolver_OmitMechanism_PresentWhenExperimentalFlagOn()
    {
        var experimental = Descriptor(CapabilityMaturity.Experimental);
        var flags = new CapabilityFlagOptions { Enabled = true };
        var context = new CapabilityGateContext { ExperimentalFlags = flags };

        var resolution = CapabilityGateResolver.Resolve(experimental, context);

        resolution.Enabled.Should().BeTrue();
        resolution.ReasonCode.Should().BeNull();
    }

    private static CapabilityDescriptor Descriptor(CapabilityMaturity maturity) => new()
    {
        Id = "temporal.filtering",
        Category = "temporal",
        Kind = CapabilityKind.Feature,
        Maturity = maturity,
    };
}
