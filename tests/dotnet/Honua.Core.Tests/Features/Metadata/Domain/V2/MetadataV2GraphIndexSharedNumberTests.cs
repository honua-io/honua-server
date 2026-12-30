// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Metadata.Domain.V2;

[Protocol(ProtocolNames.TestQuality)]
public sealed class MetadataV2GraphIndexSharedNumberTests
{
    private const int Number = 7;

    [UnitTheory]
    [Operation(Operations.Metadata)]
    [InlineData(MetadataV2ObjectType.FeatureDataset, true)]
    [InlineData(MetadataV2ObjectType.FeatureDataset, false)]
    [InlineData(MetadataV2ObjectType.Table, true)]
    [InlineData(MetadataV2ObjectType.Table, false)]
    public void StorageNumberSharedWithARaster_MeansTheFeatures_InAnyBindingOrder(MetadataV2ObjectType features, bool rasterFirst)
    {
        var snapshot = SnapshotOf(rasterFirst
            ? [("raster", MetadataV2ObjectType.RasterDataset), ("features", features)]
            : [("features", features), ("raster", MetadataV2ObjectType.RasterDataset)]);

        snapshot.Index.ResourcesByStorageLayerId[Number].Metadata.Id.Should().Be("features");
        snapshot.Index.StorageBindingsByStorageLayerId[Number].ResourceId.Should().Be("features");
        snapshot.ResolveRasterDataset(Number)!.Metadata.Id.Should().Be("raster");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void StorageNumberOfARasterOnly_LeadsToTheRaster()
    {
        var snapshot = SnapshotOf(("raster", MetadataV2ObjectType.RasterDataset));

        snapshot.Index.ResourcesByStorageLayerId[Number].Metadata.Id.Should().Be("raster");
        snapshot.ResolveRasterDataset(Number)!.Metadata.Id.Should().Be("raster");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void StorageNumberOfTwoFeatureDatasets_MeansTheFirst()
    {
        var snapshot = SnapshotOf(("one", MetadataV2ObjectType.FeatureDataset), ("two", MetadataV2ObjectType.FeatureDataset));

        snapshot.Index.ResourcesByStorageLayerId[Number].Metadata.Id.Should().Be("one");
        snapshot.ResolveRasterDataset(Number)!.Metadata.Id.Should().Be("one");
    }

    private static MetadataV2GraphSnapshot SnapshotOf(params (string Id, MetadataV2ObjectType Type)[] datasets)
        => new(
            new MetadataV2Graph
            {
                Resources = [.. datasets.Select(static dataset => new MetadataV2Object { Metadata = new() { Id = dataset.Id }, Type = dataset.Type })],
                StorageBindings =
                [
                    .. datasets.Select(static dataset => new MetadataV2StorageBinding
                    {
                        Metadata = new() { Id = $"binding-{dataset.Id}" },
                        ResourceId = dataset.Id,
                        StorageLayerId = Number,
                    }),
                ],
            },
            "\"shared-number\"",
            DateTimeOffset.UnixEpoch);
}
