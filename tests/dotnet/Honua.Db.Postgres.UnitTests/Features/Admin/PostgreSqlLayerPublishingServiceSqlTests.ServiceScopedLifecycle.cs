// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

// A layer shared by two services is enabled and disabled per service: one service's change
// never takes the layer down, or brings it back, in the other.
public sealed partial class PostgreSqlLayerPublishingServiceSqlTests
{
    private static readonly DateTimeOffset _lifecycleTime =
        DateTimeOffset.Parse("2026-12-06T20:00:00Z", CultureInfo.InvariantCulture);

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_DisableInOneService_LeavesSharingServiceActive()
    {
        var graph = CreateTwoServiceSharedLayerGraph(alphaActive: true);

        var disabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph, ServiceLifecycleChange("alpha", enabled: false), _lifecycleTime);

        LifecycleOf(disabled, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Retired);
        LifecycleOf(disabled, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Active);
        disabled.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        disabled.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        PostgreSqlLayerPublishingService.IsStorageLayerLive(disabled, 101, ServiceLifecycleChange("alpha", enabled: false))
            .Should().BeTrue();
    }

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_DisableInEveryService_RetiresBindingAndResource()
    {
        var graph = CreateTwoServiceSharedLayerGraph(alphaActive: true);

        var alphaDisabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph, ServiceLifecycleChange("alpha", enabled: false), _lifecycleTime);
        var bothDisabled = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            alphaDisabled, ServiceLifecycleChange("beta", enabled: false), _lifecycleTime);

        bothDisabled.Publications.Should().AllSatisfy(publication =>
            publication.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired));
        bothDisabled.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        bothDisabled.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Retired);
        PostgreSqlLayerPublishingService.IsStorageLayerLive(bothDisabled, 101, ServiceLifecycleChange("beta", enabled: false))
            .Should().BeFalse();
    }

    [UnitTest]
    public void BuildLayerEnabledMetadataV2Graph_ServiceWithoutThePublication_LeavesGraphUnchanged()
    {
        var graph = CreateTwoServiceSharedLayerGraph(alphaActive: true);

        var updated = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            graph, ServiceLifecycleChange("gamma", enabled: false), _lifecycleTime);

        updated.Should().BeSameAs(graph);
    }

    [UnitTest]
    public void BuildLinkedLayerMetadataV2Graph_LinkDisabledIntoSecondService_LeavesFirstServiceActive()
    {
        var graph = CreateTwoServiceSharedLayerGraph(alphaActive: true);
        graph = graph with
        {
            Publications = graph.Publications.Where(publication => publication.Metadata.Id == "pub-alpha").ToArray(),
            Services = graph.Services.Select(service => service with
            {
                PublicationIds = service.PublicationIds.Where(id => id == "pub-alpha").ToArray()
            }).ToArray()
        };

        var linked = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph, "beta", 101, "Shared layer", 4326, _lifecycleTime, enabled: false);

        LifecycleOf(linked, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Active);
        LinkedPublication(linked, "beta").Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Retired);
        linked.StorageBindings.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
        linked.Resources.Should().ContainSingle().Which.Status.Lifecycle
            .Should().Be(MetadataV2LifecycleStatus.Active);
    }

    [UnitTest]
    public void BuildLinkedLayerMetadataV2Graph_LinkEnabledIntoSecondService_KeepsFirstServiceDisabled()
    {
        var graph = CreateTwoServiceSharedLayerGraph(alphaActive: false);

        var linked = PostgreSqlLayerPublishingService.BuildLinkedLayerMetadataV2Graph(
            graph, "beta", 101, "Shared layer", 4326, _lifecycleTime, enabled: true);

        LifecycleOf(linked, "pub-alpha").Should().Be(MetadataV2LifecycleStatus.Retired);
        LifecycleOf(linked, "pub-beta").Should().Be(MetadataV2LifecycleStatus.Active);
    }

    [UnitTest]
    public void HydrateSourceGovernance_ReportsEnablementOfTheRequestedService()
    {
        var graph = PostgreSqlLayerPublishingService.BuildLayerEnabledMetadataV2Graph(
            CreateTwoServiceSharedLayerGraph(alphaActive: true),
            ServiceLifecycleChange("alpha", enabled: false),
            _lifecycleTime);
        var storageWideEnabled = new Honua.Core.Features.Admin.Domain.PublishedLayerSummary
        {
            StorageLayerId = 101,
            ServiceLayerIndex = 4,
            LayerName = "Shared layer",
            Schema = "public",
            Table = "shared",
            GeometryType = "Point",
            ServiceName = "alpha",
            Enabled = true
        };

        var alpha = PostgreSqlLayerPublishingService.HydrateSourceGovernance(storageWideEnabled, graph, "alpha");
        var beta = PostgreSqlLayerPublishingService.HydrateSourceGovernance(storageWideEnabled, graph, "beta");

        alpha.Enabled.Should().BeFalse();
        alpha.ServiceLayerIndex.Should().Be(101);
        beta.Enabled.Should().BeTrue();
    }

    private static PostgreSqlLayerPublishingService.LayerLifecycleChange ServiceLifecycleChange(
        string serviceName, bool enabled)
        => new([101], enabled, null) { ServiceName = serviceName };

    private static MetadataV2LifecycleStatus LifecycleOf(MetadataV2Graph graph, string publicationId)
        => graph.Publications.Single(publication => publication.Metadata.Id == publicationId).Status.Lifecycle;

    private static MetadataV2Graph CreateTwoServiceSharedLayerGraph(bool alphaActive)
    {
        var active = new MetadataV2Status
        {
            Lifecycle = MetadataV2LifecycleStatus.Active,
            State = MetadataV2OperationalState.Ready,
        };
        var alphaStatus = alphaActive ? active : active with { Lifecycle = MetadataV2LifecycleStatus.Retired };
        return new MetadataV2Graph
        {
            Revision = 3,
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-alpha", Name = "alpha" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-alpha"],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-beta", Name = "beta" },
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Protocols = [ServiceProtocols.FeatureServer],
                    PublicationIds = ["pub-beta"],
                },
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "resource-shared" },
                    StorageBindingIds = ["binding-shared"],
                    PrimaryStorageBindingId = "binding-shared",
                    Status = active,
                },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-shared" },
                    ResourceId = "resource-shared",
                    StorageLayerId = 101,
                    Status = active,
                },
            ],
            Publications =
            [
                CreatePublication("pub-alpha", "service-alpha", "resource-shared", "binding-shared", 101,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = alphaStatus, IsPrimary = true },
                CreatePublication("pub-beta", "service-beta", "resource-shared", "binding-shared", 101,
                    MetadataV2LayerType.EsriFeatureLayer) with { Status = active },
            ],
        };
    }
}
