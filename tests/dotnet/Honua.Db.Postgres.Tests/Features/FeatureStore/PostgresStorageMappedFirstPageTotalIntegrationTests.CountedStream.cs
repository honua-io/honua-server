// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    private IRowLevelSecurityFilterSource? _rowPolicy;
    private IFieldMaskSource? _maskPolicy;

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.LineString, 201)]
    [InlineData(MetadataV2GeometryType.Polygon, 1000)]
    public async Task TryOpenCountedPageAsync_StreamWithProbe_UsesSingleAdmission(
        MetadataV2GeometryType geometryType, int limit)
    {
        await CreateShapesAsync(geometryType);
        SetAdmissionPressure(1);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = limit };
        var backend = await ReadBackendSettingsAsync();

        await using (var page = await reader.TryOpenCountedPageAsync(1, query))
        {
            page!.TotalCount.Should().Be(250);
            var rows = await page.StreamWithProbeAsync().ToArrayAsync();
            rows.Select(row => row.Id).Should().Equal(Enumerable.Range(1, Math.Min(250, limit + 1)).Select(i => (long)i));
            rows.Should().OnlyContain(row => (string?)row.Attributes["name"] == "force_custom_plan 0 off");
        }

        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
        (await ReadBackendSettingsAsync()).Should().Be(backend);
        (await PreparedGeometrySelectAsync()).Should().Contain("::box3d");
    }

    [IntegrationTheory]
    [InlineData(201)]
    [InlineData(999)]
    [InlineData(1000)]
    public async Task TryOpenCountedPageAsync_OffsetStream_PreservesBoundedProjection(int limit)
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.expanded_shapes AS
            SELECT id + 250 * n AS id, name, geom
            FROM {_schema}.shapes CROSS JOIN generate_series(0, 4) AS n;
            """);
        var reader = CreateReader("expanded_shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = limit, Offset = 10 };

        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        page!.TotalCount.Should().Be(1250);
        var rows = await page.StreamWithProbeAsync().ToArrayAsync();
        rows.Select(row => row.Id).Should().Equal(Enumerable.Range(11, limit + 1).Select(i => (long)i));

        var statement = await PreparedGeometrySelectAsync();
        statement.Should().Contain("::box3d");
        if (limit < 1000)
        {
            statement.Should().NotContain("WINDOW served");
        }
    }

    [IntegrationTest]
    public async Task TryOpenCountedPageAsync_UnreadPageOrEarlyExit_ReleasesOneSlotAndRestoresSettings()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        using var gate = CreateCountGate();
        using var provider = CreateGatedProvider(gate);
        _provider = provider;
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 201 };
        var backend = await ReadBackendSettingsAsync();

        var unopened = await reader.TryOpenCountedPageAsync(1, query);
        unopened.Should().NotBeNull();
        gate.GetPressure().InFlight.Should().Be(1);
        await unopened!.DisposeAsync();
        await unopened.DisposeAsync();
        gate.GetPressure().InFlight.Should().Be(0);

        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        page!.TotalCount.Should().Be(250);
        await using (var stream = page.StreamWithProbeAsync().GetAsyncEnumerator())
        {
            (await stream.MoveNextAsync()).Should().BeTrue();
            stream.Current.Id.Should().Be(1);
            gate.GetPressure().InFlight.Should().Be(1);
        }

        gate.GetPressure().InFlight.Should().Be(0);
        Func<Task> reuse = async () => await page.StreamWithProbeAsync().ToArrayAsync();
        await reuse.Should().ThrowAsync<InvalidOperationException>();
        (await ReadBackendSettingsAsync()).Should().Be(backend);
    }

    [IntegrationTheory]
    [InlineData(200)]
    [InlineData(251)]
    public async Task TryOpenCountedPageAsync_ConcurrentWrites_ProbeReflectsRowsAfterCount(int expectedRows)
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 250 };
        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        page!.TotalCount.Should().Be(250);

        await fixture.ExecuteAsync(expectedRows > 250
            ? $"INSERT INTO {_schema}.points VALUES (0, 'added', ST_SetSRID(ST_MakePoint(1,1),4326))"
            : $"DELETE FROM {_schema}.points WHERE id > 200");

        var rows = await page.StreamWithProbeAsync().ToArrayAsync();
        var firstId = expectedRows > 250 ? 0 : 1;
        rows.Select(row => row.Id).Should().Equal(Enumerable.Range(firstId, expectedRows).Select(i => (long)i));
        page.TotalCount.Should().Be(250);
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task TryOpenCountedPageAsync_CancelBeforeStream_ReleasesAdmission(int offset)
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        using var gate = CreateCountGate();
        using var provider = CreateGatedProvider(gate);
        _provider = provider;
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 201, Offset = offset };
        var backend = await ReadBackendSettingsAsync();
        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Func<Task> stream = async () => await page!.StreamWithProbeAsync(cancellation.Token).ToArrayAsync();

        await stream.Should().ThrowAsync<OperationCanceledException>();
        gate.GetPressure().InFlight.Should().Be(0);
        (await ReadBackendSettingsAsync()).Should().Be(backend);
    }

    [IntegrationTest]
    public async Task ReadBufferedAsync_CancelBeforeRead_ReleasesAdmission()
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        using var gate = CreateCountGate();
        using var provider = CreateGatedProvider(gate);
        _provider = provider;
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 1000, Offset = 100 };
        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        var buffered = page.Should().BeAssignableTo<IBufferedCountedFeaturePage>().Subject;
        gate.GetPressure().InFlight.Should().Be(1);

        Func<Task> read = async () => await buffered.ReadBufferedAsync(new CancellationToken(canceled: true));
        await read.Should().ThrowAsync<OperationCanceledException>();
        gate.GetPressure().InFlight.Should().Be(0);
        Func<Task> reuse = async () => await buffered.ReadBufferedAsync();
        await reuse.Should().ThrowAsync<InvalidOperationException>();
    }

    [IntegrationTest]
    public async Task TryOpenCountedPageAsync_UnsupportedQuery_DeclinesBeforeAdmission()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 201 };
        var filtered = query with { EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [140L]) };
        var offset = query with { Offset = 100 };

        (await reader.TryOpenCountedPageAsync(1, filtered)).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, query with { Limit = 1001 })).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, query with { Offset = -1 })).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, query with { Offset = 1001 })).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, offset with { Limit = 1001 })).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, offset with { IncludeReadStateToken = true })).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, offset with { IncludeNullGeometry = true })).Should().BeNull();
        (await reader.TryOpenCountedPageAsync(1, offset with { StatementBudget = TimeSpan.FromSeconds(30) }))
            .Should().BeNull();

        await _provider.DidNotReceive().OpenConnectionAsync(Arg.Any<CancellationToken>());
        (await reader.CountAsync(1, filtered)).Should().Be(110);
    }

    [IntegrationTheory]
    [InlineData(101L, 1L)]
    [InlineData(99L, 2L)]
    public async Task TryOpenCountedPageAsync_SparseSecuredOffset_RecountsOnlyWhenPageDisappears(
        long expectedTotal, long expectedCounts)
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        using var gate = CreateCountGate();
        using var provider = CreateGatedProvider(gate);
        _provider = provider;
        _rowPolicy = Substitute.For<IRowLevelSecurityFilterSource>();
        _rowPolicy.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("\"id\" > @p0", [149L]));
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 1000, Offset = 100 };
        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        var buffered = page.Should().BeAssignableTo<IBufferedCountedFeaturePage>().Subject;
        buffered.TotalCount.Should().Be(101);
        gate.GetPressure().InFlight.Should().Be(1);

        if (expectedTotal < buffered.TotalCount)
        {
            await fixture.ExecuteAsync($"DELETE FROM {_schema}.points WHERE id > {149 + expectedTotal}");
        }

        var result = await buffered.ReadBufferedAsync();
        gate.GetPressure().InFlight.Should().Be(0);
        Func<Task> reuse = async () => await buffered.StreamWithProbeAsync().ToArrayAsync();
        await reuse.Should().ThrowAsync<InvalidOperationException>();
        result.TotalCount.Should().Be(expectedTotal);
        result.HasMoreResults.Should().BeFalse();
        long[] expectedIds = expectedTotal > query.Offset ? [250L] : [];
        result.Items.Select(item => item.Id).Should().Equal(expectedIds);
        await _rowPolicy.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());

        // The single-session fixture auto-prepares on first use. Count executions, including reused statements.
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT SUM(generic_plans + custom_plans)::bigint FROM pg_prepared_statements
            WHERE statement LIKE '%COUNT(*)%' AND statement NOT LIKE '%pg_prepared_statements%'
            """, connection);
        (await command.ExecuteScalarAsync()).Should().Be(expectedCounts);
    }

    [IntegrationTest]
    public async Task CanResolveEmptyPageFromCount_OffsetViewport_MatchesSecuredRead()
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        using var gate = CreateCountGate();
        using var provider = CreateGatedProvider(gate);
        _provider = provider;
        _rowPolicy = Substitute.For<IRowLevelSecurityFilterSource>();
        _rowPolicy.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("\"id\" > @p0", [140L]));
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 1000, Offset = 110 };

        reader.CanResolveEmptyPageFromCount(query).Should().BeTrue();
        reader.CanResolveEmptyPageFromCount(query with { Offset = 0 }).Should().BeFalse();
        reader.CanResolveEmptyPageFromCount(query with { IncludeReadStateToken = true }).Should().BeFalse();
        reader.CanResolveEmptyPageFromCount(query with { SpatialFilter = null }).Should().BeFalse();
        var total = await reader.CountAsync(1, query);
        total.Should().Be(110);
        var page = await reader.QueryAsync(1, query);
        page.Items.Should().BeEmpty();
        page.TotalCount.Should().Be(total);
        page.HasMoreResults.Should().BeFalse();
        gate.GetPressure().InFlight.Should().Be(0);
    }

    [IntegrationTest]
    public async Task TryOpenCountedPageAsync_ResolvedRowPolicy_DeclinesAndPreservesFilteredCount()
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        _rowPolicy = Substitute.For<IRowLevelSecurityFilterSource>();
        _rowPolicy.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("\"id\" > @p0", [140L]));
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 201 };

        (await reader.TryOpenCountedPageAsync(1, query)).Should().BeNull();
        await _provider.DidNotReceive().OpenConnectionAsync(Arg.Any<CancellationToken>());

        (await reader.CountAsync(1, query)).Should().Be(110);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task TryOpenCountedPageAsync_ResolvedMask_AppliesToAllRowsIncludingProbe(int offset)
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        _maskPolicy = Substitute.For<IFieldMaskSource>();
        _maskPolicy.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("name"));
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(49, 4) with { Limit = 201, Offset = offset };

        await using var page = await reader.TryOpenCountedPageAsync(1, query);
        page!.TotalCount.Should().Be(250);
        var rows = await page.StreamWithProbeAsync().ToArrayAsync();

        rows.Select(row => row.Id).Should().Equal(Enumerable.Range(offset + 1, 202).Select(id => (long)id));
        rows.Take(201).Should().OnlyContain(row => row.Geometry != null);
        rows.Should().OnlyContain(row => !row.Attributes.ContainsKey("name"));
        await _maskPolicy.Received(1).ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
        await _provider.Received(1).OpenConnectionAsync(Arg.Any<CancellationToken>());
    }
}
