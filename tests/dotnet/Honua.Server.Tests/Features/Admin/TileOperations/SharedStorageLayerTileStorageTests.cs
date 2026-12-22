// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Admin.TileOperations;

// Storage layer ids are allocated per connection, so one id can name a server-managed and a source table.
[Protocol(TestProtocols.OgcApiTiles)]
[Operation(Operations.GetTile)]
public sealed class SharedStorageLayerTileStorageTests
{
    [UnitTest]
    public void CanStoreTilesOf_EveryBindingIsServerManaged_IsAllowed()
        => CloudTileCache.CanStoreTilesOf(CreateSnapshot(sourceTables: []), 41).Should().BeTrue();

    [UnitTheory]
    [InlineData(0)]
    [InlineData(1)]
    public void CanStoreTilesOf_OneBindingReadsASourceTable_IsRefused(int sourceTable)
    {
        var snapshot = CreateSnapshot(sourceTable);

        CloudTileCache.CanStoreTilesOf(snapshot, 41).Should().BeFalse();
        CloudTileCache.CanStoreTilesOf(snapshot, 42, 41).Should().BeFalse();
    }

    private static MetadataV2GraphSnapshot CreateSnapshot(params int[] sourceTables)
    {
        var builder = new TestMetadataV2GraphBuilder();
        for (var i = 0; i < 2; i++)
        {
            builder
                .AddResource($"resource-{i}", $"layer-{i}", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding($"binding-{i}", $"resource-{i}", $"public.layer_{i}", storageLayerId: 41,
                    options: new Dictionary<string, JsonElement>
                    {
                        [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(sourceTables.Contains(i)),
                    });
        }

        return new MetadataV2GraphSnapshot(builder.Build(), "etag", DateTimeOffset.UnixEpoch);
    }
}
