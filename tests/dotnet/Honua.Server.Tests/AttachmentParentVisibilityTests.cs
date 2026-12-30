// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer;
using NSubstitute;

namespace Honua.Server.Tests;

public sealed class AttachmentParentVisibilityTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(null)]
    [InlineData("name = 'Visible'")]
    public async Task Visibility_UsesPortableFiltersAndBoundsEveryProviderRequest(string? definitionExpression)
    {
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).ProviderName.Returns(DataProviderNames.SqlServer);
        var queries = new List<FeatureQuery>();
        reader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.ArgAt<FeatureQuery>(1);
                // Simulate non-PostGIS providers' rejection of pretranslated SQL and
                // oversized IN lists rather than accepting arbitrary mock inputs.
                var requestedIds = query.ObjectIds ?? throw new InvalidOperationException("Parent IDs are required.");
                if (query.SqlFilter is not null || requestedIds.Length > 1000)
                {
                    throw new NotSupportedException("Unsupported provider query.");
                }

                queries.Add(query);
                return Task.FromResult(requestedIds.Where(id => id % 2 == 0).ToImmutableArray());
            });
        var ids = Enumerable.Range(1, 5000).Select(id => (long)id).ToArray();
        var sqlFilter = definitionExpression is null
            ? null
            : new SqlFragment("attributes->>'name' = @p0", ["Visible"]);

        var visible = await AttachmentEndpoints.FilterVisibleAttachmentParentsAsync(
            reader, 7, ids, new AttachmentParentFilter(definitionExpression, sqlFilter), CancellationToken.None);

        visible.Should().Equal(ids.Where(id => id % 2 == 0));
        queries.Should().HaveCountGreaterThan(1);
        queries.Should().OnlyContain(query =>
            query.Where == definitionExpression && query.SqlFilter == null && query.ExcludeAttributes);
        queries.SelectMany(query => query.ObjectIds ?? ImmutableArray<long>.Empty).Should().Equal(ids);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task Visibility_UsesTranslatedSqlFilter_ForPostgisProviderReader()
    {
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).ProviderName.Returns(DataProviderNames.Postgis);

        await AssertUsesSqlFilterAsync(reader);
    }

    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public async Task Visibility_UsesTranslatedSqlFilter_ForBoundStreamingReader()
    {
        var reader = Substitute.For<IFeatureReader, IStreamingFeatureStore>();

        await AssertUsesSqlFilterAsync(reader);
    }

    private static async Task AssertUsesSqlFilterAsync(IFeatureReader reader)
    {
        var queries = new List<FeatureQuery>();
        reader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.ArgAt<FeatureQuery>(1);
                var requestedIds = query.ObjectIds ?? throw new InvalidOperationException("Parent IDs are required.");
                if (requestedIds.Length > 1000)
                {
                    throw new NotSupportedException("Oversized IN list.");
                }

                queries.Add(query);
                return Task.FromResult(requestedIds.Where(id => id % 2 == 0).ToImmutableArray());
            });
        var ids = Enumerable.Range(1, 1200).Select(id => (long)id).ToArray();
        var sqlFilter = new SqlFragment(
            "(attributes->>'category' = @p0 OR attributes->>'category' = @p1)",
            ["test", "sample"]);
        var filter = new AttachmentParentFilter("category = 'test' OR category = 'sample'", sqlFilter);

        var visible = await AttachmentEndpoints.FilterVisibleAttachmentParentsAsync(
            reader, 7, ids, filter, CancellationToken.None);

        visible.Should().Equal(ids.Where(id => id % 2 == 0));
        queries.Should().HaveCountGreaterThan(1);
        queries.Should().OnlyContain(query =>
            query.SqlFilter == sqlFilter && query.Where == null && query.ExcludeAttributes);
        queries.SelectMany(query => query.ObjectIds ?? ImmutableArray<long>.Empty).Should().Equal(ids);
    }
}
