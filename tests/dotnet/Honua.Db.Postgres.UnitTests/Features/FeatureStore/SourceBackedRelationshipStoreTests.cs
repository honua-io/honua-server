// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SourceBackedRelationshipStoreTests
{
    [Theory]
    [InlineData(2055, "2055")]
    [InlineData(true, "TRUE")]
    [InlineData("O'Brien", "'O''Brien'")]
    public async Task QueryAsync_CanonicalPredicate_UsesProviderNeutralJoin(object key, string literal)
    {
        var origins = Substitute.For<IFeatureReader>();
        var children = Substitute.For<IFeatureReader>();
        origins.QueryAsync(13, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Row(901, key)]));
        children.QueryAsync(14, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Row(81, key)]));

        var result = await SourceBackedRelationshipStore.QueryReadersAsync(origins, children, 13,
            RelatedQuery.ForObjects([901], 14, "join_id", "join_id") with { Where = "details = 'low'" },
            CancellationToken.None);

        result.Items.Should().ContainSingle();
        await children.Received(1).QueryAsync(14, Arg.Is<FeatureQuery>(q => q.SqlFilter == null &&
            q.Where == "(details = 'low') AND (\"join_id\" IN (" + literal + "))"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryAsync_CallerOrder_IsAppliedByTheChildReaderBeforeThePage()
    {
        var origins = Substitute.For<IFeatureReader>();
        var children = Substitute.For<IFeatureReader>();
        origins.QueryAsync(13, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Row(901, 2055)]));
        children.QueryAsync(14, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Row(81, 2055)]));
        ImmutableArray<OrderByClause> order = [new OrderByClause("inspected_on", ascending: false, MetadataV2FieldType.Date)];

        await SourceBackedRelationshipStore.QueryReadersAsync(origins, children, 13,
            RelatedQuery.ForObjects([901], 14, "join_id", "join_id") with { OrderBy = order, Limit = 3, Offset = 3 },
            CancellationToken.None);

        await children.Received(1).QueryAsync(14, Arg.Is<FeatureQuery>(q =>
            q.OrderBy!.Value.SequenceEqual(order) && q.Limit == 4 && q.Offset == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryAsync_NonObjectIdKeys_PreservesSharedParentsAndProjection()
    {
        var origins = Substitute.For<IFeatureReader>();
        var children = Substitute.For<IFeatureReader>();
        origins.QueryAsync(13, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(3, [Row(901, 2055), Row(902, 2055), Row(903, 2068)]));
        children.QueryAsync(14, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, [Row(81, 2055), Row(82, 2068)]));
        var query = RelatedQuery.ForObjects([901, 902, 903], 14, "join_id", "join_id") with
        {
            OutFields = ["details"],
            SqlFilter = new SqlFragment("attributes->>'details' = @p0", ["flying low"])
        };

        var result = await SourceBackedRelationshipStore.QueryReadersAsync(origins, children, 13, query, CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.Items[0].Attributes[RelatedQuery.OriginObjectIdsAttribute].Should().BeEquivalentTo(new long[] { 901, 902 });
        result.Items[1].Attributes[RelatedQuery.OriginObjectIdsAttribute].Should().BeEquivalentTo(new long[] { 903 });
        result.Items.Should().OnlyContain(row => !row.Attributes.ContainsKey("join_id") && row.Attributes.ContainsKey("details"));
        await children.Received(1).QueryAsync(14, Arg.Is<FeatureQuery>(q =>
            q.OutFields!.Value.Contains("join_id") && q.SqlFilter!.Parameters.Count == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryAsync_HiddenOrMissingOrigin_DoesNotReadChildren()
    {
        var origins = Substitute.For<IFeatureReader>();
        var children = Substitute.For<IFeatureReader>();
        origins.QueryAsync(13, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Empty());

        var result = await SourceBackedRelationshipStore.QueryReadersAsync(origins, children, 13,
            RelatedQuery.ForObjects([901], 14, "join_id", "join_id"), CancellationToken.None);

        result.Items.Should().BeEmpty();
        await children.DidNotReceiveWithAnyArgs().QueryAsync(default, default, default);
    }

    [Fact]
    public async Task QueryRelatedAsync_ManagedResources_KeepsManagedRelationshipStore()
    {
        var managed = Substitute.For<IRelationshipStore>();
        var expected = QueryResult<Feature>.Create(1, [Row(81, 2055)]);
        var query = RelatedQuery.ForObjects([901], 14, "join_id", "join_id");
        managed.QueryRelatedAsync(default, default!, default).ReturnsForAnyArgs(expected);
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "test", DateTimeOffset.UtcNow));
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(), new FeatureDataProviderRegistry([]));

        var result = await new SourceBackedRelationshipStore(managed, graph, router, null).QueryRelatedAsync(13, query);

        result.Items.Should().ContainSingle().Which.Id.Should().Be(81);
        await managed.Received(1).QueryRelatedAsync(13, Arg.Is<RelatedQuery>(q => q.RelatedLayerId == 14 && q.ObjectIds.SequenceEqual(query.ObjectIds)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryRelatedAsync_WithoutMetadataGraph_KeepsManagedRelationshipStore()
    {
        var managed = Substitute.For<IRelationshipStore>();
        var query = RelatedQuery.ForObjects([901], 14, "join_id", "join_id");

        await new SourceBackedRelationshipStore(managed, null, null, null).QueryRelatedAsync(13, query);

        await managed.Received(1).QueryRelatedAsync(13, Arg.Is<RelatedQuery>(q => q.RelatedLayerId == 14 && q.ObjectIds.SequenceEqual(query.ObjectIds)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task QueryReadersAsync_OrderByMaskedJoinKey_IsRejectedBeforeReading()
    {
        var origins = Substitute.For<IFeatureReader>();
        var children = Substitute.For<IFeatureReader>();
        var query = RelatedQuery.ForObjects([901], 14, "join_id", "join_id") with
        {
            OrderBy = [new OrderByClause("join_id", ascending: true)],
        };

        var act = () => SourceBackedRelationshipStore.QueryReadersAsync(
            origins, children, 13, query, CancellationToken.None, destinationMasks: ["join_id"]);

        await act.Should().ThrowAsync<MaskedFieldReferenceException>();
        await origins.DidNotReceiveWithAnyArgs().QueryAsync(default, default, default);
        await children.DidNotReceiveWithAnyArgs().QueryAsync(default, default, default);
    }

    [Fact]
    public async Task QueryReadersAsync_MaskedNonJoinAttributeReturnedByReader_IsStrippedFromOutput()
    {
        var origins = Substitute.For<IFeatureReader>();
        var children = Substitute.For<IFeatureReader>();
        origins.QueryAsync(13, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Row(901, 2055)]));
        var childAttrs = new Dictionary<string, object?>
        {
            ["join_id"] = 2055,
            ["details"] = "visible",
            ["internal_notes"] = "secret",
        }.ToImmutableDictionary();
        children.QueryAsync(14, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(81, null, childAttrs)]));

        var result = await SourceBackedRelationshipStore.QueryReadersAsync(
            origins, children, 13, RelatedQuery.ForObjects([901], 14, "join_id", "join_id"),
            CancellationToken.None, destinationMasks: ["internal_notes"]);

        result.Items.Should().ContainSingle();
        result.Items[0].Attributes.Should().ContainKey("details").And.NotContainKey("internal_notes");
    }

    [Fact]
    public async Task QueryRelatedAsync_HiddenSchemaColumnAndHiddenJoinKey_AreEnforcedWithoutPolicyMasks()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(13, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Row(901, 2055)]));
        reader.QueryAsync(14, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(81, null, new Dictionary<string, object?>
            {
                ["join_id"] = 2055,
                ["details"] = "ok",
                ["internal_notes"] = "secret",
            }.ToImmutableDictionary())]));
        var emptyMasks = Substitute.For<IFieldMaskSource>();
        emptyMasks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        var store = CreateSourceBackedStore(reader, emptyMasks);

        var orderByHidden = () => store.QueryRelatedAsync(13,
            RelatedQuery.ForObjects([901], 14, "join_id", "join_id") with
            {
                OrderBy = [new OrderByClause("internal_notes", ascending: true)],
            });
        await orderByHidden.Should().ThrowAsync<MaskedFieldReferenceException>();

        var hiddenJoin = () => store.QueryRelatedAsync(13,
            RelatedQuery.ForObjects([901], 14, "join_id", "internal_notes"));
        await hiddenJoin.Should().ThrowAsync<MaskedFieldReferenceException>();

        var result = await store.QueryRelatedAsync(13, RelatedQuery.ForObjects([901], 14, "join_id", "join_id"));
        result.Items.Should().ContainSingle();
        result.Items[0].Attributes.Should().ContainKey("details").And.NotContainKey("internal_notes");
        await reader.Received(1).QueryAsync(14, Arg.Is<FeatureQuery>(q =>
            q.EnforcedMaskedFields.HasValue && q.EnforcedMaskedFields.Value.Contains("internal_notes")),
            Arg.Any<CancellationToken>());
    }

    private static SourceBackedRelationshipStore CreateSourceBackedStore(IFeatureReader reader, IFieldMaskSource fieldMasks)
    {
        var service = new MetadataV2Service { Metadata = new() { Id = "svc" } };
        var resources = CreateHiddenFieldResources();
        var bindings = new[]
        {
            CreateSourceBinding("binding-13", "parents", 13),
            CreateSourceBinding("binding-14", "children", 14),
        };
        var publications = bindings.Select(binding => new MetadataV2Layer
        {
            Metadata = new() { Id = "pub-" + binding.ResourceId },
            ResourceId = binding.ResourceId,
            ServiceId = service.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
        }).ToArray();
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph
            {
                Services = [service],
                Resources = resources,
                StorageBindings = bindings,
                Publications = publications,
            }, "test", DateTimeOffset.UtcNow));
        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(reader);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(), new FeatureDataProviderRegistry([provider]), DataProviderNames.Postgis);
        return new SourceBackedRelationshipStore(Substitute.For<IRelationshipStore>(), graph, router, null, fieldMasks);
    }

    private static MetadataV2Object[] CreateHiddenFieldResources() =>
    [
        new MetadataV2Object
        {
            Metadata = new() { Id = "parents" },
            Type = MetadataV2ObjectType.Table,
            StorageBindingIds = ["binding-13"],
            SchemaFields =
            [
                new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                new() { Name = "join_id", Type = MetadataV2FieldType.Integer },
            ],
        },
        new MetadataV2Object
        {
            Metadata = new() { Id = "children" },
            Type = MetadataV2ObjectType.Table,
            StorageBindingIds = ["binding-14"],
            SchemaFields =
            [
                new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                new() { Name = "join_id", Type = MetadataV2FieldType.Integer },
                new() { Name = "details", Type = MetadataV2FieldType.String },
                new() { Name = "internal_notes", SourceColumn = "raw_notes", Type = MetadataV2FieldType.String, Hidden = true },
            ],
        },
    ];

    private static MetadataV2StorageBinding CreateSourceBinding(string id, string resourceId, int layerId) => new()
    {
        Metadata = new() { Id = id },
        ResourceId = resourceId,
        StorageType = MetadataV2StorageType.RelationalTable,
        StorageLayerId = layerId,
        Locator = "public." + resourceId,
        Options = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["sourceBacked"] = System.Text.Json.JsonSerializer.SerializeToElement(true),
        },
    };

    private static Feature Row(long id, object key) => Feature.Create(id, null,
        new Dictionary<string, object?> { ["join_id"] = key, ["details"] = "flying low" }.ToImmutableDictionary());
}
