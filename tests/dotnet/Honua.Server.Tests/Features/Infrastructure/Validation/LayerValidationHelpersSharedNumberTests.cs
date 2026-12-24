// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Services;
using Honua.Server.Features.Protocols.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.Validation;

// A dataset with storage layer number 5 is published as three layers. Two of them show the same rows.
[Protocol(Honua.TestKit.Constants.ProtocolNames.TestQuality)]
public sealed class LayerValidationHelpersSharedNumberTests
{
    private const string DatasetNumber = "5";

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_CallerMayReadNoLayer_IsRefusedByTheAccessCheck()
    {
        var (context, _) = Build(primary: null, readable: []);

        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber);

        validation.IsValid.Should().BeFalse();
        validation.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task AdvertisedCollectionId_PrimaryLayerNotReadable_LeadsBackToTheAdvertisedLayer()
    {
        var (context, snapshot) = Build(primary: "red-private", readable: ["red-public", "blue-public"]);

        foreach (var layer in snapshot.Graph.Publications.Where(static layer => layer.Metadata.Id != "red-private"))
        {
            var advertised = LayerValidationHelpers.AdvertisedCollectionId(snapshot, layer, snapshot.ResolveResource(layer))!;
            var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
                context, advertised, snapshot, preferExactPublicationId: true);

            validation.Publication!.Metadata.Id.Should().Be(layer.Metadata.Id);
        }

        var numbered = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber);
        numbered.Publication!.Metadata.Id.Should().Be("red-public", "it shows the rows of the primary layer");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_CallerMayReadOnlyAnotherLayerThanThePrimary_NumberIsRefused()
    {
        var (context, snapshot) = Build(primary: "red-private", readable: ["blue-public"]);
        var readable = snapshot.Graph.Publications.Single(static layer => layer.Metadata.Id == "blue-public");

        var numbered = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber);
        var named = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            LayerValidationHelpers.AdvertisedCollectionId(snapshot, readable, snapshot.ResolveResource(readable))!,
            snapshot,
            preferExactPublicationId: true);

        numbered.IsValid.Should().BeFalse();
        numbered.ErrorResult.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        named.Publication!.Metadata.Id.Should().Be("blue-public");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_NoPrimaryLayerAndOneReadable_NumberIsRefused()
    {
        var (context, _) = Build(primary: null, readable: ["blue-public"]);

        var numbered = () => LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber);

        await numbered.Should().ThrowAsync<PublishedLayerNotNamedException>();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task EvaluateLayerReadAccess_OnlyAnotherLayerServesTheProtocol_NumberDoesNotSwitchToIt()
    {
        var (_, original) = Build(primary: "red-public", readable: ["red-public", "blue-public"]);
        var (context, _) = Serve(original.Graph with
        {
            Services =
            [
                .. original.Graph.Services.Select(static service => service.Metadata.Id == "service-blue-public"
                    ? service with { Protocols = ["OgcFeatures", "OData"] }
                    : service),
            ],
        });

        var features = await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(context, 5, "OgcFeatures");
        var odata = await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(context, 5, "OData");

        features.Service!.Metadata.Id.Should().Be("service-red-public");
        odata.NotFound.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_PrimaryLayerWithdrawn_NumberDoesNotMoveToAnotherLayer()
    {
        var (_, original) = Build(primary: "red-public", readable: ["red-public", "blue-public"]);
        var (context, snapshot) = Serve(original.Graph with
        {
            Publications =
            [
                .. original.Graph.Publications.Where(static layer => layer.Metadata.Id != "red-private")
                    .Select(static layer => layer.IsPrimary
                        ? layer with { Status = layer.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired } }
                        : layer),
            ],
        });
        var remaining = snapshot.Graph.Publications.Single(static layer => layer.Metadata.Id == "blue-public");

        var number = SharedLayerName.ForStorageNumber(snapshot, 5);
        var access = await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(context, 5, "OgcFeatures");

        number.Means(remaining).Should().BeFalse();
        access.NotFound.Should().BeTrue();
        (await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(context, 7, "OgcFeatures"))
            .NotFound.Should().BeTrue("the layer number they share stays with the primary layer too");
        LayerValidationHelpers.AdvertisedCollectionId(snapshot, remaining, snapshot.ResolveResource(remaining)).Should().Be("blue-public");
    }

    // No dataset has storage layer number 7, so it is the layer number that all three layers share.
    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task EvaluateLayerReadAccess_SharedLayerNumber_NeverLeadsToAnotherLayerThanThePrimary()
    {
        var (_, original) = Build(primary: "red-private", readable: ["blue-public"]);
        var (context, _) = Serve(original.Graph with
        {
            Services =
            [
                .. original.Graph.Services.Select(static service => service.Metadata.Id == "service-blue-public"
                    ? service with { Protocols = ["OgcFeatures", "OData"] }
                    : service),
            ],
        });

        var features = await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(context, 7, "OgcFeatures");
        var odata = await LayerValidationHelpers.EvaluateLayerReadAccessV2Async(context, 7, "OData");

        features.Decision.IsAllowed.Should().BeFalse();
        odata.Decision.IsAllowed.Should().BeFalse();
    }

    [UnitTheory]
    [Operation(Operations.Metadata)]
    [InlineData("red-public", 5)]
    [InlineData("blue-public", 7)]
    public void PublicTileLayerId_SharedDatasetNumber_LeadsBackToTheDescribedLayer(string layerId, int expected)
    {
        var (_, snapshot) = Build(primary: "red-public", readable: []);
        var layer = snapshot.Graph.Publications.Single(candidate => candidate.Metadata.Id == layerId);

        TileJsonEndpoints.ResolvePublicTileLayerId(snapshot, layer, routeLayerId: 7).Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ODataCatalog_OnlyAnotherLayerThanThePrimaryServesOData_ListsNoNumberThatIsThenRefused()
    {
        var (_, original) = Build(primary: "red-public", readable: ["red-public", "blue-public"]);
        var (context, _) = Serve(original.Graph with
        {
            Services =
            [
                .. original.Graph.Services.Select(static service => service.Metadata.Id == "service-blue-public"
                    ? service with { Protocols = ["OData"] }
                    : service),
            ],
        });

        (await ODataV2Lookups.ResolveAllODataPublicationsAsync(context, CancellationToken.None)).Should().BeEmpty();
    }

    [UnitTheory]
    [Operation(Operations.Metadata)]
    [InlineData("red-public")]
    [InlineData("red-private", "red-public")]
    [InlineData("red-public", "blue-public", "red-private")]
    public async Task ValidateCollection_OtherLayersPublishedOrWithdrawn_NumberStillMeansThePrimaryLayer(params string[] published)
    {
        var (_, original) = Build(primary: "red-public", readable: ["red-public", "blue-public", "red-private"]);
        var (context, snapshot) = Serve(original.Graph with
        {
            Publications = [.. published.Select(id => original.Graph.Publications.Single(layer => layer.Metadata.Id == id))],
        });

        var numbered = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber, snapshot);

        numbered.Publication!.Metadata.Id.Should().Be("red-public");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_PrimaryLayerReadable_NumberMeansThePrimaryLayer()
    {
        var (context, snapshot) = Build(primary: "blue-public", readable: ["red-public", "blue-public"]);

        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber);

        validation.Publication!.Metadata.Id.Should().Be("blue-public");
        LayerValidationHelpers.AdvertisedCollectionId(snapshot, validation.Publication, validation.Resource).Should().Be(DatasetNumber);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_AnotherLayerHasThatLayerNumber_NumberStillMeansThePrimaryLayer()
    {
        var (_, original) = Build(primary: "blue-public", readable: ["red-public", "blue-public"]);
        var (context, snapshot) = Serve(original.Graph with
        {
            Publications = [.. original.Graph.Publications.Select(static layer => layer.Metadata.Id == "red-public"
                ? layer with { Identifier = new MetadataV2LayerIdentifier { Value = DatasetNumber, IsNumeric = true } }
                : layer with { Metadata = layer.Metadata with { Title = DatasetNumber } })],
        });

        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(context, DatasetNumber, snapshot);
        var sibling = snapshot.Graph.Publications.Single(static layer => layer.Metadata.Id == "red-public");

        validation.Publication!.Metadata.Id.Should().Be("blue-public");
        LayerValidationHelpers.AdvertisedCollectionId(snapshot, sibling, snapshot.ResolveResource(sibling)).Should().Be("red-public");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ValidateCollection_AnotherLayerIsTitledLikeTheDataset_ReadAndEditUseTheAdvertisedLayer()
    {
        var (_, original) = Build(primary: "red-public", readable: []);
        var graph = original.Graph with
        {
            Publications =
            [
                .. original.Graph.Publications.Select(static layer => layer with
                {
                    Identifier = new MetadataV2LayerIdentifier { Value = string.Empty },
                    Metadata = layer.Metadata with { Title = layer.Metadata.Id == "blue-public" ? "Parcels" : "Red parcels" },
                }),
            ],
        };
        var (context, snapshot) = Serve(graph with
        {
            Services = [.. graph.Services.Select(static service => service with
            {
                AccessPolicy = new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = true },
            })],
        });
        var primary = snapshot.Graph.Publications.Single(static layer => layer.Metadata.Id == "red-public");

        var read = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, "parcels", snapshot, preferExactPublicationId: true, preferAdvertisedCollectionId: true);
        var edit = await LayerValidationHelpers.ValidateCollectionWriteAccessV2Async(context, "parcels");

        LayerValidationHelpers.AdvertisedCollectionId(snapshot, primary, snapshot.ResolveResource(primary)).Should().Be("parcels");
        read.Publication!.Metadata.Id.Should().Be("red-public");
        edit.Publication!.Metadata.Id.Should().Be("red-public");
    }

    private static (HttpContext Context, MetadataV2GraphSnapshot Snapshot) Build(string? primary, string[] readable)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("dataset", "parcels")
            .AddStorageBinding("storage", "dataset", "public.parcels", storageLayerId: 5);
        foreach (var layerId in new[] { "red-private", "red-public", "blue-public" })
        {
            builder = builder
                .AddService($"service-{layerId}", $"service-{layerId}", protocols: ["OgcFeatures"],
                    accessPolicy: new AccessPolicy { AllowAnonymous = readable.Contains(layerId) })
                .AddPublication(layerId, $"service-{layerId}", "dataset", layerIndex: 7, storageBindingId: "storage", isPrimary: layerId == primary);
        }

        var graph = builder.Build();
        graph = graph with
        {
            Publications =
            [
                .. graph.Publications.Select(static layer => layer with
                {
                    PermanentFilter = new MetadataV2PermanentFilter { Expression = $"colour = '{layer.Metadata.Id.Split('-')[0]}'" },
                }),
            ],
        };
        return Serve(graph);
    }

    private static (HttpContext Context, MetadataV2GraphSnapshot Snapshot) Serve(MetadataV2Graph graph)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph))
            .BuildServiceProvider();
        return (
            new DefaultHttpContext { RequestServices = services, User = new ClaimsPrincipal(new ClaimsIdentity()) },
            new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UtcNow));
    }
}
