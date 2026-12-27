// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed class GeoServicesAttachmentObjectIdTests
{
    [UnitTest]
    public async Task ResolveAsync_CustomObjectId_ReturnsStorageIdWithoutGetByPublicId()
    {
        var resource = CustomObjectIdLayer();
        var stored = Feature.Create(99, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Feature?>(new InvalidOperationException("public object id used as storage id")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        var filters = SuccessFilters();

        var feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
            reader, filters, resource, 3, 7, CancellationToken.None);

        feature.Should().NotBeNull();
        feature!.Value.Id.Should().Be(99);
    }

    [UnitTest]
    public async Task ResolveAsync_MissingCustomObjectId_ReturnsNull()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty)));

        var feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
            reader, SuccessFilters(), CustomObjectIdLayer(), 3, 7, CancellationToken.None);

        feature.Should().BeNull("an absent parent must not become a default value-type feature");
        await reader.DidNotReceive().GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveAsync_NonmatchingCustomObjectId_ReturnsNull()
    {
        var stored = Feature.Create(99, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 8L));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));

        var feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
            reader, SuccessFilters(), CustomObjectIdLayer(), 3, 7, CancellationToken.None);

        feature.Should().BeNull("a returned row with a different public id is not the requested parent");
    }

    [UnitTest]
    public async Task ResolveAsync_CustomObjectIdWithZeroStorageId_ReturnsTheRealRow()
    {
        var stored = Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));

        var feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
            reader, SuccessFilters(), CustomObjectIdLayer(), 3, 7, CancellationToken.None);

        feature.Should().NotBeNull("absence cannot be inferred from a zero storage id");
        feature!.Value.Attributes["gid"].Should().Be(7L);
        feature.Value.Id.Should().Be(0);
    }

    [UnitTest]
    public async Task ResolveAsync_SyntheticObjectId_UsesGetAsync()
    {
        var stored = Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty);
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(3, 7, Arg.Any<CancellationToken>()).Returns(Task.FromResult<Feature?>(stored));

        var feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(
            reader, SuccessFilters(), SyntheticObjectIdLayer(), 3, 7, CancellationToken.None);

        feature!.Value.Id.Should().Be(7);
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveStorageIdsAsync_CustomObjectId_MapsPublicIdToStorageId()
    {
        var stored = Feature.Create(99, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));

        var resolved = await GeoServicesFeatureObjectIdResolver.ResolveStorageIdsAsync(
            reader, SuccessFilters(), CustomObjectIdLayer(), 3, [7L], CancellationToken.None);

        resolved.Should().ContainKey(7);
        resolved[7].Should().Be(99);
        await reader.DidNotReceive().GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveStorageIdsAsync_SyntheticObjectId_IsIdentityAndDoesNotQuery()
    {
        var reader = Substitute.For<IFeatureReader>();

        var resolved = await GeoServicesFeatureObjectIdResolver.ResolveStorageIdsAsync(
            reader, SuccessFilters(), SyntheticObjectIdLayer(), 3, [7L], CancellationToken.None);

        resolved[7].Should().Be(7);
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task RequireAttachmentFeature_CustomObjectId_ResolvesBeforeAttach()
    {
        var stored = Feature.Create(99, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Feature?>(new InvalidOperationException("public object id used as storage id")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        reader.QueryObjectIdsAsync(3, Arg.Is<FeatureQuery>(q => q.ObjectIds != null && q.ObjectIds.Value.Contains(99L)), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray.Create(99L)));
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        var feature = await AttachmentEndpoints.RequireAttachmentFeatureAsync(
            context,
            reader,
            SuccessFilters(),
            CustomObjectIdLayer(),
            3,
            7,
            CancellationToken.None);

        feature!.Value.Id.Should().Be(99);
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task RequireAttachmentFeature_ResolvedParentNotVisibleInPublishedSource_IsNotFound()
    {
        var stale = Feature.Create(99, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stale))));
        reader.QueryObjectIdsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray<long>.Empty));
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };

        var feature = await AttachmentEndpoints.RequireAttachmentFeatureAsync(
            context,
            reader,
            SuccessFilters(),
            CustomObjectIdLayer(),
            3,
            7,
            CancellationToken.None);

        feature.Should().BeNull("a parent the published source no longer returns must not expose attachments");
        context.Response.Body.Length.Should().BePositive("the caller receives a not-found response");
    }

    [UnitTest]
    public void VisibleAttachmentStorageIds_KeepsPublicIdsWhoseStorageIdIsVisible()
    {
        var visible = AttachmentEndpoints.VisibleAttachmentStorageIds(
            [7L, 8L],
            new Dictionary<long, long> { [7] = 99, [8] = 100 },
            [99L]);

        visible.Should().ContainSingle();
        visible[7].Should().Be(99);
    }

    [UnitTest]
    public async Task QueryAttachments_UsesStorageIdAndKeepsPublicParentObjectId()
    {
        var store = Substitute.For<IAttachmentStore>();
        store.ListAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Array.Empty<Attachment>()));
        var context = new DefaultHttpContext();

        var result = await AttachmentHandler.QueryAttachmentsAsync(
            3,
            [7L],
            returnUrl: false,
            AttachmentQueryFilter.None,
            store,
            NullLogger<AttachmentOperations>.Instance,
            context,
            CancellationToken.None,
            new Dictionary<long, long> { [7] = 99 });

        await store.Received(1).ListAsync(3, 99L, Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListAsync(3, 7L, Arg.Any<CancellationToken>());
        var ok = result.Should().BeOfType<Ok<AttachmentQueryResponse>>().Subject;
        ok.Value!.AttachmentGroups.Should().ContainSingle();
        ok.Value.AttachmentGroups[0].ParentObjectId.Should().Be(7);
    }

    [UnitTest]
    public async Task ResolveAsync_LegacySourceObjectId_ResolvesPublicIdBeforeStorageRead()
    {
        var stored = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 1899L));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Feature?>(new InvalidOperationException("source id used as storage id")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger },
                new() { Name = "id", Type = MetadataV2FieldType.BigInteger }
            ]
        };
        var filters = SuccessFilters();
        var feature = await GeoServicesFeatureObjectIdResolver.ResolveAsync(reader, filters, resource, 3, 1899, CancellationToken.None);
        feature!.Value.Id.Should().Be(1);
        var ids = await GeoServicesFeatureObjectIdResolver.ResolveStorageIdsAsync(reader, filters, resource, 3, [1899L], CancellationToken.None);
        ids[1899].Should().Be(1);
    }

    [UnitTest]
    public void AttachmentQueryFilter_RepeatedAndExcessiveFacets_DeduplicatesAndCaps()
    {
        var types = Enumerable.Range(0, 1_000).Select(static i => i % 2 == 0 ? "png" : "PNG").ToImmutableArray();
        var keywords = Enumerable.Range(0, 500).Select(static i => $"tag-{i}").ToImmutableArray();

        var filter = new AttachmentQueryFilter
        {
            AttachmentTypes = types,
            Keywords = keywords
        };

        filter.AttachmentTypes.Should().Equal("png");
        filter.Keywords.Should().HaveCount(AttachmentQueryFilter.MaxFacetEntries);
    }

    private static MetadataV2Object CustomObjectIdLayer()
        => new()
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "gid",
                    Type = MetadataV2FieldType.BigInteger,
                    SemanticRoles = ["id.primary"]
                }
            ]
        };

    private static MetadataV2Object SyntheticObjectIdLayer()
        => new()
        {
            SchemaFields = []
        };

    private static IFilterExpressionService SuccessFilters()
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("gid = @p", new object?[] { 7L })));
        return filters;
    }
}
