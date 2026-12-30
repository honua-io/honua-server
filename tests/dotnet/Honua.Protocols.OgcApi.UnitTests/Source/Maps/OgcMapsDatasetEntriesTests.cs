// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Maps.Handlers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Maps;

[Protocol(TestProtocols.OgcApiMaps)]
public sealed class OgcMapsDatasetEntriesTests
{
    [UnitTheory]
    [InlineData("status = 'open'", null, new[] { "pub-first", "pub-second" })]
    [InlineData("status = 'open'", "status = 'closed'", new[] { "pub-first", "pub-second" })]
    [InlineData("status = 'open'", "status = 'open'", new[] { "pub-first" })]
    [InlineData(null, null, new[] { "pub-first" })]
    public void EnumerateDatasetEntries_DatasetPublishedTwice_ListsEveryLayerThatShowsOtherRows(
        string? firstFilter,
        string? secondFilter,
        string[] expected)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res", "roads", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind", "res", "roads", storageLayerId: 1)
            .AddService("svc", "catalog", protocols: [ServiceProtocols.OgcApiMaps])
            .AddPublication("pub-first", "svc", "res", layerIndex: 0)
            .AddPublication("pub-second", "svc", "res", layerIndex: 1)
            .Build();
        var publications = graph.Publications.Select(publication => publication with
        {
            PermanentFilter = (publication.Metadata.Id == "pub-first" ? firstFilter : secondFilter) is { } expression
                ? new MetadataV2PermanentFilter { Expression = expression }
                : null,
        });
        var snapshot = new MetadataV2GraphSnapshot(
            graph with { Publications = [.. publications] }, "etag-1", DateTimeOffset.UtcNow);

        var entries = OgcMapsResourceResolver.EnumerateDatasetEntries(snapshot, NullLogger.Instance);

        entries.Select(static entry => entry.Source!.Value.Publication.Metadata.Id).Should().Equal(expected);
    }

    [UnitTheory]
    [InlineData("features")]
    [InlineData("raster")]
    public void EnumerateDatasetEntries_RasterAndFeaturesShareANumber_UsesTheOneListedFirst(string first)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("features", "roads", MetadataV2ObjectType.FeatureDataset)
            .AddResource("raster", "roads", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("bind-features", "features", "roads", storageLayerId: 1)
            .AddStorageBinding("bind-raster", "raster", "rasters", storageLayerId: 1)
            .AddService("svc", "catalog", protocols: [ServiceProtocols.OgcApiMaps])
            .AddPublication("pub-features", "svc", "features", layerIndex: 0)
            .AddPublication("pub-raster", "svc", "raster", layerIndex: 1)
            .Build();
        var snapshot = new MetadataV2GraphSnapshot(
            graph with { StorageBindings = [.. graph.StorageBindings.OrderBy(binding => binding.ResourceId == first ? 0 : 1)] },
            "etag-1",
            DateTimeOffset.UtcNow);

        OgcMapsResourceResolver.EnumerateDatasetEntries(snapshot, NullLogger.Instance)
            .Should().ContainSingle().Which.Resource.Metadata.Id.Should().Be(first);
    }
}
