// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin.TileOperations;

[Protocol(TestProtocols.OgcApiTiles)]
public sealed class MvtTileCacheSharedStorageLayerTests
{
    private const int SharedStorageLayerId = 41;
    private const string OpenResourceId = "open";
    private const string RestrictedResourceId = "restricted";

    [UnitTest]
    public void Validate_TwoResourcesOnOneStorageLayerId_IsAccepted()
        => MetadataV2GraphValidator.Validate(CreateGraph(OpenResourceId, RestrictedResourceId)).Errors.Should().BeEmpty();

    [UnitTheory]
    [InlineData(OpenResourceId, RestrictedResourceId)]
    [InlineData(RestrictedResourceId, OpenResourceId)]
    public async Task ExecuteAsync_ResourcesShareAStorageLayerId_EachCallerGetsTheTileOfItsPolicy(string first, string second)
    {
        var caller = string.Empty;
        var rows = Substitute.For<IRowLevelSecurityFilterSource>();
        rows.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<MetadataV2Object>().Metadata.Id == RestrictedResourceId
                ? new SqlFragment("\"tenant\" = @p0", [caller])
                : null);
        var graph = CreateGraph(first, second);
        using var services = CreateServices(graph, rows);
        var restricted = graph.Resources.Single(static resource => resource.Metadata.Id == RestrictedResourceId);

        caller = "tenant-a";
        var tileOfA = await ServeTileAsync(services, restricted);
        caller = "tenant-b";
        var tileOfB = await ServeTileAsync(services, restricted);

        tileOfA.Should().Be("tenant-a");
        tileOfB.Should().Be("tenant-b");
    }

    private static async Task<string> ServeTileAsync(ServiceProvider services, MetadataV2Object resource)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        var result = await VectorTileExecution.ExecuteAsync(
            context,
            CreateTileProvider(LayerReadSecurityResolver.FromServices(services), resource),
            SharedStorageLayerId,
            tileCol: 0,
            tileRow: 0,
            zoomLevel: 0,
            await VectorTileQuery.ForLayerAsync(
                context, new TileLayerSource(resource, $"{resource.Metadata.Id}-binding"), new FeatureQuery()),
            new TileOptions(),
            new TileLimits(),
            CancellationToken.None,
            serviceId: "parcels",
            layerId: resource.Metadata.Id,
            tileMatrixSetId: "WebMercatorQuad");
        return Encoding.UTF8.GetString(result.Should().BeOfType<FileContentHttpResult>().Subject.FileContents.Span);
    }

    // Reads as a reader bound to the resource does: the tile holds the rows the resource's own policy selects.
    private static ITileProvider CreateTileProvider(LayerReadSecurityResolver readSecurity, MetadataV2Object resource)
    {
        var provider = Substitute.For<ITileProvider>();
        provider.GetMvtTileAsync(
                Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(),
                Arg.Any<FeatureQuery?>(), Arg.Any<TileOptions>(), Arg.Any<TileLimits>(),
                Arg.Any<GridGeometry?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var query = await readSecurity.ApplyAsync(resource, new FeatureQuery(), CancellationToken.None);
                return (byte[]?)Encoding.UTF8.GetBytes((string)query.EnforcedSqlFilter!.Parameters[0]!);
            });
        return provider;
    }

    private static MetadataV2Graph CreateGraph(string first, string second)
        => new TestMetadataV2GraphBuilder()
            .AddResource(first, first)
            .AddResource(second, second)
            .AddStorageBinding($"{first}-binding", first, first, storageLayerId: SharedStorageLayerId)
            .AddStorageBinding($"{second}-binding", second, second, storageLayerId: SharedStorageLayerId)
            .AddService("parcels", "parcels", protocols: [ServiceProtocols.OgcApiTiles])
            .AddPublication($"{first}-layer", "parcels", first, layerIndex: 0, storageBindingId: $"{first}-binding")
            .AddPublication($"{second}-layer", "parcels", second, layerIndex: 1, storageBindingId: $"{second}-binding")
            .Build();

    private static ServiceProvider CreateServices(MetadataV2Graph graph, IRowLevelSecurityFilterSource rows)
    {
        var services = new ServiceCollection();
        services.AddSingleton(MvtTileCacheTests.CreateFakeStorage().Storage);
        services.AddSingleton(Options.Create(new CloudStorageOptions { Enabled = true }));
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(graph));
        services.AddSingleton(rows);
        return services.BuildServiceProvider();
    }
}
