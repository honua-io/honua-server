// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed class ServiceExtentMetadataTests
{
    private const int UnprojectableSrid = 999_999;

    [UnitTest]
    public async Task CreateServiceMetadataCacheRequest_LayersInDifferentSpatialReferences_StatesTheUnionInTheServiceReference()
    {
        var (extent, cacheControl) = await ReadServiceExtentAsync(
            Layer(MetadataV2SpatialReference.Wgs84, new() { West = -123, South = 37, East = -122, North = 38 }),
            Layer(MetadataV2SpatialReference.WebMercator, new() { West = 0, South = 0, East = 1113194.9079, North = 1118889.9749 }));

        extent!.SpatialReference!.Wkid.Should().Be(4326);
        extent.Xmin.Should().BeApproximately(-123, 1e-6);
        extent.Ymin.Should().BeApproximately(0, 1e-6);
        extent.Xmax.Should().BeApproximately(10, 1e-6);
        extent.Ymax.Should().BeApproximately(38, 1e-6);
        cacheControl.Should().BeEmpty();
    }

    [UnitTest]
    public async Task CreateServiceMetadataCacheRequest_LayerThatCannotBeProjected_IsLeftOutOfTheExtent()
    {
        var (extent, cacheControl) = await ReadServiceExtentAsync(
            Layer(MetadataV2SpatialReference.Wgs84, new() { West = 1, South = 2, East = 3, North = 4 }),
            Layer(new() { Srid = UnprojectableSrid }, new() { West = 6_000_000, South = 2_000_000, East = 6_100_000, North = 2_100_000 }));

        (extent!.Xmin, extent.Ymin, extent.Xmax, extent.Ymax).Should().Be((1d, 2d, 3d, 4d));
        cacheControl.Should().Be("no-store", "an incomplete extent must not be served from the document cache");
    }

    private static async Task<(ExtentInfo? Extent, string CacheControl)> ReadServiceExtentAsync(
        params (MetadataV2Layer, MetadataV2Object)[] layers)
    {
        using var services = new ServiceCollection()
            .AddSingleton<ICoordinateTransformService, WellKnownCoordinateTransformService>()
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var input = new ServiceMetadataCacheKeyInput
        {
            Snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph(), "test", DateTimeOffset.UnixEpoch),
            Service = new MetadataV2Service { SpatialReference = MetadataV2SpatialReference.Wgs84 },
            Publications = layers,
            Limits = new QueryLimits(),
            SupportsGeobufOutput = false,
            SupportsAttachmentUploads = false,
            BranchVersioningEnabled = false,
            VersionManagementEnabled = false,
            OfflineSyncEnabled = false,
            VersionManagementServerUrl = string.Empty,
        };

        var response = await FeatureServerEndpoints
            .CreateServiceMetadataCacheRequest(input, context, CancellationToken.None)
            .BuildAsync();
        return (response.FullExtent, context.Response.Headers.CacheControl.ToString());
    }

    private static (MetadataV2Layer, MetadataV2Object) Layer(MetadataV2SpatialReference spatialReference, MetadataV2Bbox bbox)
        => (new MetadataV2Layer(), new MetadataV2Object
        {
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = spatialReference,
                GeometryType = MetadataV2GeometryType.Point,
                Bbox = bbox,
            },
        });
}
