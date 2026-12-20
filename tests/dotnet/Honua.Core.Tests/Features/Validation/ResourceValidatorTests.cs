// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Core.Tests.Features.Validation;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ResourceValidatorTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerV2Async_WhenLayerIndexSharedWithRasterSidecar_ResolvesStorageBackedResource()
    {
        var provider = new TestMetadataV2GraphProvider(SharedLayerIndexGraph());
        var validator = new ResourceValidator(provider);

        var result = await validator.ValidateLayerV2Async(2000);

        result.IsValid.Should().BeTrue();
        result.Resource.Should().NotBeNull();
        // Must NOT resolve to the raster sidecar (res-image-layer-2000), whose primary
        // storage binding has no integer StorageLayerId.
        result.Resource!.Metadata.Id.Should().Be("res-layer-2000");

        var snapshot = await provider.GetCurrentAsync();
        snapshot.ResolveStorageLayerId(result.Resource).Should().Be(2000);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionV2Async_WithIntegerId_ResolvesStorageBackedResource()
    {
        var provider = new TestMetadataV2GraphProvider(SharedLayerIndexGraph());
        var validator = new ResourceValidator(provider);

        var result = await validator.ValidateCollectionV2Async("2000");

        result.IsValid.Should().BeTrue();
        result.Resource!.Metadata.Id.Should().Be("res-layer-2000");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceLayerV2Async_WithProtocol_PrefersCanonicalPublicationType()
    {
        var provider = new TestMetadataV2GraphProvider(MixedProtocolPublicationGraph());
        var validator = new ResourceValidator(provider);

        var result = await validator.ValidateServiceLayerV2Async(
            "mixed-service",
            7,
            ServiceProtocols.FeatureServer);

        result.IsValid.Should().BeTrue();
        result.Resource.Resource.Metadata.Id.Should().Be("res-feature");
        result.Resource.Publication.PublicationType.Should().Be(MetadataV2LayerType.EsriFeatureLayer);
        result.Resource.Snapshot.Should().BeSameAs(await provider.GetCurrentAsync());
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceLayerV2Async_MapServer_UsesFeaturePublicationFallback()
    {
        var graph = MixedProtocolPublicationGraph();
        graph = graph with
        {
            Services =
            [
                graph.Services[0] with
                {
                    Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.MapServer],
                },
            ],
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(graph));

        var result = await validator.ValidateServiceLayerV2Async(
            "mixed-service",
            7,
            ServiceProtocols.MapServer);

        result.IsValid.Should().BeTrue();
        result.Resource.Resource.Metadata.Id.Should().Be("res-feature");
        result.Resource.Publication.PublicationType.Should().Be(MetadataV2LayerType.EsriFeatureLayer);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceLayerV2Async_WithSharedName_ResolvesProtocolSpecificService()
    {
        var graph = MixedProtocolPublicationGraph();
        graph = graph with
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-aggregate", Name = "shared" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.OgcFeatures],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature", Name = "shared" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.FeatureServer],
                },
            ],
            Publications =
            [
                graph.Publications[0] with { ServiceId = "service-aggregate" },
                graph.Publications[1] with
                {
                    Metadata = new MetadataV2ObjectMetadata
                    {
                        Id = "pub-disabled-feature",
                        Name = "7",
                    },
                    ServiceId = "service-aggregate",
                },
                graph.Publications[1] with { ServiceId = "service-feature" },
            ],
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(graph));

        var result = await validator.ValidateServiceLayerV2Async(
            "shared",
            7,
            ServiceProtocols.FeatureServer);

        result.IsValid.Should().BeTrue();
        result.Resource.Service.Metadata.Id.Should().Be("service-feature");
        result.Resource.Resource.Metadata.Id.Should().Be("res-feature");
        result.Resource.Publication.PublicationType.Should().Be(MetadataV2LayerType.EsriFeatureLayer);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceLayerV2Async_ExactServiceIdWithMissingLayer_DoesNotFallThroughToNameMatch()
    {
        var graph = MixedProtocolPublicationGraph();
        var exactIdService = graph.Services[0] with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "route-token", Name = "exact-service" },
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = [],
        };
        var nameMatchedService = exactIdService with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-by-name", Name = "route-token" },
            PublicationIds = ["pub-feature"],
        };
        graph = graph with
        {
            Services = [exactIdService, nameMatchedService],
            Publications =
            [
                graph.Publications[1] with { ServiceId = nameMatchedService.Metadata.Id },
            ],
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(graph));

        var result = await validator.ValidateServiceLayerV2Async(
            exactIdService.Metadata.Id,
            7,
            ServiceProtocols.FeatureServer);

        result.IsValid.Should().BeFalse();
        result.ErrorCode.Should().Be(ResourceValidationError.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceLayerV2Async_ExactServiceIdWithDisabledProtocol_DoesNotFallThroughToNameMatch()
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(ExactIdProtocolCollisionGraph()));

        var result = await validator.ValidateServiceLayerV2Async(
            "route-token",
            7,
            ServiceProtocols.FeatureServer);

        result.IsValid.Should().BeFalse();
        result.ErrorCode.Should().Be(ResourceValidationError.NotFound);
        result.ErrorMessage.Should().Contain("Service").And.NotContain("Layer");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceLayerV2Async_InactiveExactServiceId_DoesNotFallThroughToUnscopedNameMatch()
    {
        var graph = ExactIdProtocolCollisionGraph();
        graph = graph with
        {
            Services = graph.Services
                .Select(service => service.Metadata.Id == "route-token"
                    ? service with
                    {
                        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired },
                    }
                    : service)
                .ToArray(),
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(graph));

        var result = await validator.ValidateServiceLayerV2Async("route-token", 7);

        result.IsValid.Should().BeFalse();
        result.ErrorCode.Should().Be(ResourceValidationError.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_WithSharedName_ResolvesProtocolSpecificService()
    {
        var graph = MixedProtocolPublicationGraph();
        graph = graph with
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-aggregate", Name = "shared" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.OgcFeatures],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-feature", Name = "shared" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.FeatureServer],
                },
            ],
            Publications =
            [
                graph.Publications[0] with { ServiceId = "service-aggregate" },
                graph.Publications[1] with { ServiceId = "service-feature" },
            ],
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(graph));

        var result = await validator.ValidateServiceV2Async("shared", ServiceProtocols.FeatureServer);

        result.IsValid.Should().BeTrue();
        result.Resource!.Metadata.Id.Should().Be("service-feature");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_VectorTileServerOnSplitServices_ResolvesFeatureLayerService()
    {
        // A name split into per-publication services, all listing VectorTileServer (e.g. after a
        // by-name protocol update). No EsriVectorTileLayer exists; the feature layer is tileable.
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(
            SplitVectorTileGraph(("service-ogc", MetadataV2LayerType.OgcCollection),
                                 ("service-feature", MetadataV2LayerType.EsriFeatureLayer))));

        var result = await validator.ValidateServiceV2Async("shared", ServiceProtocols.VectorTileServer);

        result.IsValid.Should().BeTrue();
        result.Resource!.Metadata.Id.Should().Be("service-feature");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_VectorTileServerWithTwoFeatureLayerServices_RemainsNotFound()
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(
            SplitVectorTileGraph(("service-feature-a", MetadataV2LayerType.EsriFeatureLayer),
                                 ("service-feature-b", MetadataV2LayerType.EsriFeatureLayer))));

        var result = await validator.ValidateServiceV2Async("shared", ServiceProtocols.VectorTileServer);

        result.IsValid.Should().BeFalse();
        result.ErrorCode.Should().Be(ResourceValidationError.NotFound);
    }

    private static MetadataV2Graph SplitVectorTileGraph(
        params (string ServiceId, MetadataV2LayerType Type)[] services)
    {
        var graph = MixedProtocolPublicationGraph();
        return graph with
        {
            Services = [.. services.Select(service => new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = service.ServiceId, Name = "shared" },
                Status = ActiveStatus(),
                Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.MapServer, ServiceProtocols.VectorTileServer],
            })],
            Publications = [.. services.Select((service, index) => graph.Publications[1] with
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "pub-" + service.ServiceId, Name = "7" },
                ResourceId = index == 0 ? "res-ogc" : "res-feature",
                ServiceId = service.ServiceId,
                PublicationType = service.Type,
            })],
        };
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_ExactServiceIdWithDisabledProtocol_DoesNotFallThroughToNameMatch()
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(ExactIdProtocolCollisionGraph()));

        var result = await validator.ValidateServiceV2Async(
            "route-token",
            ServiceProtocols.FeatureServer);

        result.IsValid.Should().BeFalse();
        result.ErrorCode.Should().Be(ResourceValidationError.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_InactiveExactServiceId_DoesNotFallThroughToRoutableNameMatch()
    {
        var exactIdService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "route-token", Name = "inactive-service" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired },
            Protocols = [ServiceProtocols.GPServer],
        };
        var nameMatchedService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "active-service", Name = "route-token" },
            Status = ActiveStatus(),
            Protocols = [ServiceProtocols.GPServer],
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(
            new MetadataV2Graph { Services = [exactIdService, nameMatchedService] }));

        var protocolResult = await validator.ValidateServiceV2Async(
            exactIdService.Metadata.Id,
            ServiceProtocols.GPServer);
        var unscopedResult = await validator.ValidateServiceV2Async(exactIdService.Metadata.Id);

        protocolResult.IsValid.Should().BeFalse();
        protocolResult.ErrorCode.Should().Be(ResourceValidationError.NotFound);
        unscopedResult.IsValid.Should().BeFalse();
        unscopedResult.ErrorCode.Should().Be(ResourceValidationError.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_WithSharedGpServerName_PrefersGeoprocessingService()
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-aggregate", Name = "shared" },
                    Status = ActiveStatus(),
                    ServiceType = MetadataV2ServiceType.EsriFeatureService,
                    Route = "/rest/services/shared/FeatureServer",
                    Protocols = ServiceProtocols.All,
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "service-gp", Name = "shared" },
                    Status = ActiveStatus(),
                    ServiceType = MetadataV2ServiceType.Custom,
                    Route = "/rest/services/shared/GPServer",
                    Protocols = [ServiceProtocols.GPServer],
                },
            ],
        };
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(graph));

        var result = await validator.ValidateServiceV2Async("shared", ServiceProtocols.GPServer);

        result.IsValid.Should().BeTrue();
        result.Resource!.Metadata.Id.Should().Be("service-gp");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateServiceV2Async_PublicationlessGpServerRequiresServingLifecycle()
    {
        foreach (var lifecycle in new[]
                 {
                     MetadataV2LifecycleStatus.Draft,
                     MetadataV2LifecycleStatus.Archived,
                     MetadataV2LifecycleStatus.Retired,
                 })
        {
            var service = new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "service-gp", Name = "geoprocessing" },
                Status = new MetadataV2Status { Lifecycle = lifecycle },
                Route = "/rest/services/geoprocessing/GPServer",
                Protocols = [ServiceProtocols.GPServer],
            };
            var validator = new ResourceValidator(new TestMetadataV2GraphProvider(
                new MetadataV2Graph { Services = [service] }));

            var protocolResult = await validator.ValidateServiceV2Async(
                service.Metadata.Id,
                ServiceProtocols.GPServer);
            var unscopedResult = await validator.ValidateServiceV2Async(service.Metadata.Id);

            protocolResult.IsValid.Should().BeFalse($"{lifecycle} services must not be routable");
            protocolResult.ErrorCode.Should().Be(ResourceValidationError.NotFound);
            unscopedResult.IsValid.Should().BeFalse($"{lifecycle} services must not be routable");
            unscopedResult.ErrorCode.Should().Be(ResourceValidationError.NotFound);
        }
    }

    private static MetadataV2Graph ExactIdProtocolCollisionGraph()
    {
        var graph = MixedProtocolPublicationGraph();
        var exactIdService = graph.Services[0] with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "route-token", Name = "exact-service" },
            Protocols = [ServiceProtocols.OgcFeatures],
            PublicationIds = [],
        };
        var nameMatchedService = exactIdService with
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "service-by-name", Name = "route-token" },
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = ["pub-feature"],
        };
        return graph with
        {
            Services = [exactIdService, nameMatchedService],
            Publications =
            [
                graph.Publications[1] with { ServiceId = nameMatchedService.Metadata.Id },
            ],
        };
    }

    private static MetadataV2Graph MixedProtocolPublicationGraph()
    {
        return new MetadataV2Graph
        {
            Revision = 1,
            Environment = "Production",
            GeneratedAt = DateTimeOffset.Parse(
                "2026-06-01T00:00:00Z",
                System.Globalization.CultureInfo.InvariantCulture),
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-ogc", Name = "OGC resource" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    Status = ActiveStatus(),
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-feature", Name = "FeatureServer resource" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    Status = ActiveStatus(),
                },
            ],
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "mixed-service", Name = "mixed-service" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.OgcFeatures, ServiceProtocols.FeatureServer],
                },
            ],
            Publications =
            [
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-ogc", Name = "7" },
                    Status = ActiveStatus(),
                    ResourceId = "res-ogc",
                    ServiceId = "mixed-service",
                    PublicationType = MetadataV2LayerType.OgcCollection,
                    Identifier = new MetadataV2LayerIdentifier { Value = "7", IsNumeric = true },
                },
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-feature", Name = "7" },
                    Status = ActiveStatus(),
                    ResourceId = "res-feature",
                    ServiceId = "mixed-service",
                    PublicationType = MetadataV2LayerType.EsriFeatureLayer,
                    Identifier = new MetadataV2LayerIdentifier { Value = "7", IsNumeric = true },
                },
            ],
        };
    }

    private static MetadataV2Graph SharedLayerIndexGraph()
    {
        return new MetadataV2Graph
        {
            Revision = 1,
            Environment = "Production",
            GeneratedAt = DateTimeOffset.Parse("2026-06-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-image-layer-2000", Name = "Browser Points imagery" },
                    Type = MetadataV2ObjectType.RasterDataset,
                    Status = ActiveStatus(),
                    StorageBindingIds = ["storage-image-layer-2000"],
                    PrimaryStorageBindingId = "storage-image-layer-2000",
                },
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-2000", Name = "Browser Points" },
                    Type = MetadataV2ObjectType.FeatureDataset,
                    Status = ActiveStatus(),
                    StorageBindingIds = ["storage-layer-2000"],
                    PrimaryStorageBindingId = "storage-layer-2000",
                },
            ],
            StorageBindings =
            [
                // Raster sidecar: no integer storage-layer handle.
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "storage-image-layer-2000", Name = "storage-image-layer-2000" },
                    Status = ActiveStatus(),
                    ResourceId = "res-image-layer-2000",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = "honua.raster_data",
                    StorageLayerId = null,
                },
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "storage-layer-2000", Name = "storage-layer-2000" },
                    Status = ActiveStatus(),
                    ResourceId = "res-layer-2000",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = "public.features",
                    StorageLayerId = 2000,
                },
            ],
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-browser-compat-image", Name = "browser_compat" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.ImageServer],
                },
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc-browser-compat-map", Name = "browser_compat" },
                    Status = ActiveStatus(),
                    Protocols = [ServiceProtocols.OgcApiMaps],
                },
            ],
            Publications =
            [
                // Raster sidecar publication ordered first — the previous
                // FirstOrDefault(LayerIndex == 2000) match returned this resource,
                // which has no integer StorageLayerId and caused OGC API Maps 404s.
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-browser-compat-image-2000", Name = "2000" },
                    Status = ActiveStatus(),
                    ResourceId = "res-image-layer-2000",
                    ServiceId = "svc-browser-compat-image",
                    StorageBindingId = "storage-image-layer-2000",
                    PublicationType = MetadataV2LayerType.EsriImageLayer,
                    Identifier = new MetadataV2LayerIdentifier { Value = "2000", IsNumeric = true },
                },
                new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub-browser-compat-map-2000", Name = "2000" },
                    Status = ActiveStatus(),
                    ResourceId = "res-layer-2000",
                    ServiceId = "svc-browser-compat-map",
                    StorageBindingId = "storage-layer-2000",
                    PublicationType = MetadataV2LayerType.EsriMapLayer,
                    Identifier = new MetadataV2LayerIdentifier { Value = "2000", IsNumeric = true },
                },
            ],
        };
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerV2Async_TwoServicesWithLayerZero_ResolvesByStorageIdAndRejectsAmbiguousIndex()
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(TwoServicesWithLayerZeroGraph()));

        var byStorageA = await validator.ValidateLayerV2Async(10);
        byStorageA.IsValid.Should().BeTrue();
        byStorageA.Resource!.Metadata.Id.Should().Be("res-a");

        var byStorageB = await validator.ValidateLayerV2Async(11);
        byStorageB.IsValid.Should().BeTrue();
        byStorageB.Resource!.Metadata.Id.Should().Be("res-b");

        var ambiguous = await validator.ValidateLayerV2Async(0);
        ambiguous.IsValid.Should().BeFalse();
        ambiguous.ErrorCode.Should().Be(ResourceValidationError.AmbiguousIdentifier);
        ambiguous.ErrorMessage.Should().Contain("svc-a").And.Contain("svc-b");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionV2Async_TwoServicesWithLayerZero_ResolvesByStorageIdAndReturnsNotFoundForIndexZero()
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(TwoServicesWithLayerZeroGraph()));

        var byStorage = await validator.ValidateCollectionV2Async("11");
        byStorage.IsValid.Should().BeTrue();
        byStorage.Resource!.Metadata.Id.Should().Be("res-b");

        var missing = await validator.ValidateCollectionV2Async("0");
        missing.IsValid.Should().BeFalse();
        missing.ErrorCode.Should().Be(ResourceValidationError.NotFound);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollectionV2Async_DeletedOrDisabledStorageLayer_DoesNotFallBackToAnotherLayersServiceIndex()
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(RetiredAndActiveNumericGraph()));

        var disabledLookup = await validator.ValidateCollectionV2Async("1");
        disabledLookup.IsValid.Should().BeFalse();
        disabledLookup.ErrorCode.Should().Be(ResourceValidationError.NotFound);

        var activeLookup = await validator.ValidateCollectionV2Async("4");
        activeLookup.IsValid.Should().BeTrue();
        activeLookup.Resource!.Metadata.Id.Should().Be("res-other");
    }

    [UnitTheory]
    [InlineData(MetadataV2LifecycleStatus.Draft, false)]
    [InlineData(MetadataV2LifecycleStatus.Retired, false)]
    [InlineData(MetadataV2LifecycleStatus.Archived, false)]
    [InlineData(MetadataV2LifecycleStatus.Deprecated, true)]
    public async Task ValidateCollectionV2Async_NameOrId_ResolvesOnlyServedResources(MetadataV2LifecycleStatus lifecycle, bool served)
    {
        var validator = new ResourceValidator(new TestMetadataV2GraphProvider(new MetadataV2Graph
        {
            Resources = [FeatureResource("res-a", "parcels", "storage-1") with { Status = new MetadataV2Status { Lifecycle = lifecycle } }]
        }));

        (await validator.ValidateCollectionV2Async("parcels")).IsValid.Should().Be(served);
        (await validator.ValidateCollectionV2Async("res-a")).IsValid.Should().Be(served);
    }

    private static MetadataV2Graph RetiredAndActiveNumericGraph() => new()
    {
        Resources =
        [
            FeatureResource("res-retired", "old_layer", "storage-1") with
            {
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired }
            },
            FeatureResource("res-other", "other_layer", "storage-4"),
        ],
        StorageBindings =
        [
            RelationalBinding("storage-1", "res-retired", 1),
            RelationalBinding("storage-4", "res-other", 4),
        ],
        Services = [ProtocolService("svc-a"), ProtocolService("svc-b")],
        Publications =
        [
            FeaturePub("pub-retired-0", ("svc-a", "res-retired", "storage-1")) with
            {
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Retired }
            },
            FeaturePub("pub-other-1", ("svc-b", "res-other", "storage-4")) with
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "pub-other-1", Name = "1" },
                Identifier = new MetadataV2LayerIdentifier { Value = "1", IsNumeric = true }
            },
        ],
    };

    private static MetadataV2Graph TwoServicesWithLayerZeroGraph()
        => new()
        {
            Resources = [FeatureResource("res-a", "parcels_a", "storage-10"), FeatureResource("res-b", "roads_b", "storage-11")],
            StorageBindings = [RelationalBinding("storage-10", "res-a", 10), RelationalBinding("storage-11", "res-b", 11)],
            Services = [ProtocolService("svc-a"), ProtocolService("svc-b")],
            Publications = [FeaturePub("pub-a-0", ("svc-a", "res-a", "storage-10")), FeaturePub("pub-b-0", ("svc-b", "res-b", "storage-11"))],
        };

    private static MetadataV2Object FeatureResource(string id, string name, string bindingId)
        => new() { Metadata = new() { Id = id, Name = name }, Type = MetadataV2ObjectType.FeatureDataset, Status = ActiveStatus(), StorageBindingIds = [bindingId], PrimaryStorageBindingId = bindingId };

    private static MetadataV2StorageBinding RelationalBinding(string id, string datasetId, int storageLayerId)
        => new() { Metadata = new() { Id = id, Name = id }, Status = ActiveStatus(), ObjectId = datasetId, StorageType = MetadataV2StorageType.RelationalTable, Locator = $"public.{datasetId}", StorageLayerId = storageLayerId };

    private static MetadataV2Service ProtocolService(string id)
        => new() { Metadata = new() { Id = id, Name = id }, Status = ActiveStatus(), Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures, ServiceProtocols.OData] };

    private static MetadataV2Layer FeaturePub(string id, (string ServiceId, string DatasetId, string BindingId) target)
        => new() { Metadata = new() { Id = id, Name = "0" }, Status = ActiveStatus(), ObjectId = target.DatasetId, ServiceId = target.ServiceId, StorageBindingId = target.BindingId, LayerTypeValue = MetadataV2LayerType.EsriFeatureLayer, Identifier = new() { Value = "0", IsNumeric = true }, IsPrimary = true };

    private static MetadataV2Status ActiveStatus()
        => new() { Lifecycle = MetadataV2LifecycleStatus.Active };
}
