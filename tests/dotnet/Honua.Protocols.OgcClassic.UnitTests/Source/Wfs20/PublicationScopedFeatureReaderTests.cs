// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Update)]
public sealed class PublicationScopedFeatureReaderTests
{
    private static readonly MetadataV2Layer North = Layer("north");
    private static readonly MetadataV2Layer South = Layer("south");

    [UnitTest]
    public async Task QueryAsync_RowsOfTwoLayers_ReadsEachRowUnderItsOwnLayer()
    {
        var found = await ReadAsync((1, North), (2, South));

        found.Should().BeEquivalentTo([1L, 2L]);
    }

    [UnitTest]
    public async Task QueryAsync_RowItsOwnLayerHides_IsNotReturned()
    {
        var found = await ReadAsync((1, South), (2, South));

        found.Should().BeEquivalentTo([2L]);
    }

    [UnitTest]
    public async Task QueryAsync_RowAddressedThroughTwoLayers_MustBeServedByBoth()
    {
        var found = await ReadAsync((1, North), (1, South), (3, North), (3, South));

        found.Should().BeEquivalentTo([3L]);
    }

    private static async Task<IEnumerable<long>> ReadAsync(params (long Id, MetadataV2Layer Layer)[] addressed)
    {
        var reader = new PublicationScopedFeatureReader(
            LayerFilteredStore(),
            addressed.ToLookup(static row => row.Id, static row => row.Layer));
        var ids = addressed.Select(static row => row.Id).Distinct().ToImmutableArray();

        var page = await reader.QueryAsync(1, new FeatureQuery { ObjectIds = ids });

        return page.Items.Select(static row => row.Id);
    }

    // North serves rows 1 and 3, South rows 2 and 3.
    private static IFeatureReader LayerFilteredStore()
    {
        var store = Substitute.For<IFeatureReader>();
        store.QueryAsync(default, default, default).ReturnsForAnyArgs(call =>
        {
            long[] served = LayerDefinitionFilterScope.Current == North ? [1, 3] : LayerDefinitionFilterScope.Current == South ? [2, 3] : [];
            var rows = call.ArgAt<FeatureQuery>(1).ObjectIds!.Value.Intersect(served).Select(static id => Feature.Create(id, null)).ToImmutableArray();
            return QueryResult<Feature>.Create(rows.Length, rows);
        });
        return store;
    }

    private static MetadataV2Layer Layer(string id) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        ServiceId = "service",
        ResourceId = "resource",
    };
}
