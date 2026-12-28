// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerLayerProtocolTests
{
    [UnitTest]
    [Operation(Operations.Export)]
    public async Task ExportImageAsync_WhenImageServerDisabledOnLayer_ReturnsNotFoundForStorageAndPublicationRoutes()
    {
        var provider = BuildProviderWithLayerDisabledImageServer();
        var rasterStore = Substitute.For<IRasterStore>();
        var zarrReader = Substitute.For<IZarrRasterSliceReader>();
        var tempFiles = Substitute.For<ITemporaryFileService>();
        var handler = new ImageServerExportHandler(
            provider,
            new ImageServerExportBackend(rasterStore, zarrReader),
            tempFiles,
            NullLogger<ImageServerExportHandler>.Instance);
        var request = new ExportImageRequest { Bbox = "-1, -1, 1, 1", Size = "64,64", Format = "png", F = "image" };

        var byLayerContext = CreateContext();
        var byLayerResult = await handler.ExportImageAsync(byLayerContext, 1, request);
        await AssertNotFoundAsync(byLayerContext, byLayerResult);

        var byPubContext = CreateContext();
        var byPubResult = await handler.ExportImageAsync(
            byPubContext, 1, request, "pub-raster-disabled", AuthorizationOperation.Export);
        await AssertNotFoundAsync(byPubContext, byPubResult);

        await rasterStore.DidNotReceiveWithAnyArgs().QueryRastersAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateLayerAndPublicationAsync_WhenImageServerDisabledOnLayer_ReturnNotFound()
    {
        var provider = BuildProviderWithLayerDisabledImageServer();
        var resolver = new MetadataV2ImageServerLayerResolver(
            Substitute.For<IResourceValidator>(),
            provider,
            Substitute.For<IRasterStore>());

        var layerResult = await resolver.ValidateLayerAsync(
            1, CreateContext(), AuthorizationOperation.Query, CancellationToken.None);
        var pubResult = await resolver.ValidatePublicationAsync(
            "svc-raster", "pub-raster-disabled", 1, 0, CreateContext(), AuthorizationOperation.Query, CancellationToken.None);

        layerResult.ErrorResult.Should().NotBeNull();
        pubResult.ErrorResult.Should().NotBeNull();
        await AssertNotFoundAsync(CreateContext(), layerResult.ErrorResult!);
        await AssertNotFoundAsync(CreateContext(), pubResult.ErrorResult!);
    }

    [UnitTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Metadata)]
    public void ResolveServiceRelationships_WhenFeatureServerDisabledOnLayer_OmitsDisabledLayerRelationships()
    {
        var (snapshot, pairs) = BuildDisabledRelationshipGraph();

        var resolved = FeatureServerEndpoints.ResolveServiceRelationships(pairs, snapshot);

        resolved.Clashes.Should().BeEmpty();
        resolved.Classes.Should().BeEmpty();
    }

    private static (MetadataV2GraphSnapshot Snapshot, (MetadataV2Layer, MetadataV2Object)[] Pairs)
        BuildDisabledRelationshipGraph()
    {
        var origin = CreateRelatedResource(new RelatedResourceSpec
        {
            Id = "res-parcels",
            Name = "parcels",
            RelatedId = "res-owners",
            Role = "origin",
            OriginField = "parcel_id",
            DestinationField = "owner_id",
        });
        var destination = CreateRelatedResource(new RelatedResourceSpec
        {
            Id = "res-owners",
            Name = "owners",
            RelatedId = "res-parcels",
            Role = "destination",
            OriginField = "owner_id",
            DestinationField = "parcel_id",
        });
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-rel", Name = "rel-svc" },
            Protocols = [ServiceProtocols.FeatureServer, ServiceProtocols.Wfs20],
        };
        var parcelsPub = CreateRelPublication("parcels", "res-parcels", 0);
        var disabledOwnersPub = CreateRelPublication("owners", "res-owners", 1) with
        {
            DisabledProtocols = [ServiceProtocols.FeatureServer],
        };
        var snapshot = new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Services = [service],
                Resources = [origin, destination],
                Publications = [parcelsPub, disabledOwnersPub],
            },
            "etag-rel",
            DateTimeOffset.UtcNow);
        return (snapshot, [(parcelsPub, origin), (disabledOwnersPub, destination)]);
    }

    private static MetadataV2Layer CreateRelPublication(string name, string resourceId, int index)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{name}", Name = name },
            ServiceId = "svc-rel",
            ResourceId = resourceId,
            LayerIndex = index,
            IsPrimary = true,
        };

    private static MetadataV2Object CreateRelatedResource(RelatedResourceSpec spec) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = spec.Id, Name = spec.Name },
        Relationships =
        [
            new MetadataV2Relationship
            {
                Id = "parcel-owners",
                Name = spec.Name,
                RelatedResourceId = spec.RelatedId,
                Role = spec.Role,
                OriginField = spec.OriginField,
                DestinationField = spec.DestinationField,
                Cardinality = "one-to-many",
                GeoServicesRelationshipId = 0,
            },
        ],
    };

    private sealed record RelatedResourceSpec
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string RelatedId { get; init; }
        public required string Role { get; init; }
        public required string OriginField { get; init; }
        public required string DestinationField { get; init; }
    }

    private static TestMetadataV2GraphProvider BuildProviderWithLayerDisabledImageServer()
    {
        var policy = new AccessPolicy { AllowAnonymous = true };
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-raster-1", "dem", MetadataV2ObjectType.RasterDataset, accessPolicy: policy)
            .AddStorageBinding("bind-raster-1", "res-raster-1", "rasters:1", storageLayerId: 1)
            .AddService(
                "svc-raster",
                "svc-raster",
                protocols: [ServiceProtocols.ImageServer, ServiceProtocols.Wcs],
                accessPolicy: policy)
            .AddPublication(
                "pub-raster-disabled",
                "svc-raster",
                "res-raster-1",
                layerIndex: 0,
                serviceLocalId: "dem",
                storageBindingId: "bind-raster-1")
            .Build();

        var updatedPublications = graph.Publications
            .Select(static pub => pub with { DisabledProtocols = [ServiceProtocols.ImageServer] })
            .ToArray();
        return new TestMetadataV2GraphProvider(graph with { Publications = updatedPublications });
    }

    private static DefaultHttpContext CreateContext()
        => ImageServerTestFixtures.CreateContext(
            "/rest/services/svc-raster/ImageServer/exportImage",
            services => services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>());

    private static async Task AssertNotFoundAsync(DefaultHttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status404NotFound);
        error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }
}
