// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Domain;

namespace Honua.Core.Tests.Features.Capabilities;

public sealed class AdoptedLifecycleDefaultsTests
{
    private static readonly CapabilityRegistry Registry = new();

    public static TheoryData<string, CapabilityMaturity> AdoptedDescriptors => new()
    {
        { "serve.3d-tiles-scene", CapabilityMaturity.Experimental },
        { "serve.i3s-scene", CapabilityMaturity.Experimental },
        { "serve.3d-geovolumes", CapabilityMaturity.Experimental },
        { "scene.catalog", CapabilityMaturity.Experimental },
        { "scene.bim-ingest", CapabilityMaturity.Experimental },
        { "scene.pointcloud-ingest", CapabilityMaturity.Experimental },
        { "alerts.geofence", CapabilityMaturity.Preview },
        { "realtime.feature-streams", CapabilityMaturity.Experimental },
        { "sync.offline", CapabilityMaturity.Preview },
        { "admin.multi-tenancy", CapabilityMaturity.Internal },
    };

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(AdoptedDescriptors))]
    public void AdoptedDescriptor_HasLifecycleAndFourteenStateDenominator(
        string capabilityId,
        CapabilityMaturity expectedMaturity)
    {
        CapabilityDescriptor? descriptor = Registry.Find(capabilityId);
        descriptor.Should().NotBeNull();
        CapabilityDescriptor requiredDescriptor = descriptor!;
        requiredDescriptor.Maturity.Should().Be(expectedMaturity);

        CapabilityResolution disabled = Registry.Resolve(capabilityId, CapabilityGateContext.Default);
        disabled.Enabled.Should().BeFalse("every adopted lifecycle row is default-off");
        disabled.ReasonCode.Should().Be(CapabilityReasonCodes.ExperimentalDisabled);

        var enabledFlags = new CapabilityFlagOptions();
        enabledFlags.Capabilities[capabilityId] = new ExperimentalCapabilityFlag { Enabled = true };
        CapabilityResolution enabled = Registry.Resolve(capabilityId, new CapabilityGateContext
        {
            Edition = HonuaEdition.Enterprise,
            ExperimentalFlags = enabledFlags,
        });
        enabled.Enabled.Should().BeTrue("each row has an independent canonical opt-in");
        enabled.ReasonCode.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CustomerAlertingLifecycle_RemainsPreviewWithoutGaReceipts()
    {
        // Operator ruling 2026-09-04: section 7.3 conditional GA is not pursued for
        // 2026.1. Existing qualification tests prove the feature; they are not GA
        // receipts. A future GA claim must deliberately replace this lifecycle-truth
        // contract with the reviewed promotion receipts, rather than drifting one
        // registry, entitlement, or generated-data surface independently.
        Registry.Find("alerts.geofence")!.Maturity.Should().Be(CapabilityMaturity.Preview);

        var customerAlertingKeys = CapabilityKeyCatalog.All
            .Where(capability => capability.Category is FeatureCatalog.Categories.Alerts
                or FeatureCatalog.Categories.Channels)
            .ToArray();

        customerAlertingKeys.Should().NotBeEmpty();
        customerAlertingKeys.Should().OnlyContain(
            capability => capability.Status == CapabilityKeyCatalog.PreviewStatus,
            "every trigger and delivery channel is part of the Preview customer-alerting claim");
    }
}
