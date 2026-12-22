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
    [UnitTheory]
    [InlineData(new[] { false, false }, true)]
    [InlineData(new[] { true, false }, false)]
    [InlineData(new[] { false, true }, false)]
    public void CanStoreTilesOf_BindingsShareAStorageLayerId_RefusesWhenOneReadsASourceTable(bool[] sourceBacked, bool stored)
    {
        var builder = new TestMetadataV2GraphBuilder();
        for (var i = 0; i < sourceBacked.Length; i++)
        {
            builder
                .AddResource($"resource-{i}", $"layer-{i}", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding($"binding-{i}", $"resource-{i}", $"public.layer_{i}", storageLayerId: 41,
                    options: new Dictionary<string, JsonElement>
                    {
                        [FeatureStorageMapping.SourceBackedOption] = JsonSerializer.SerializeToElement(sourceBacked[i]),
                    });
        }

        var snapshot = new MetadataV2GraphSnapshot(builder.Build(), "etag", DateTimeOffset.UnixEpoch);

        CloudTileCache.CanStoreTilesOf(snapshot, 41).Should().Be(stored);
        CloudTileCache.CanStoreTilesOf(snapshot, 42, 41).Should().Be(stored);
    }
}
