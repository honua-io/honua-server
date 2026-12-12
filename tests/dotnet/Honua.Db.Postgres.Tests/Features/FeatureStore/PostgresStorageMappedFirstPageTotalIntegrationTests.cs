// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class PostgresStorageMappedFirstPageTotalIntegrationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string OnePass = "honua:first-page-total";
    private string _schema = null!;
    private NpgsqlDataSource _source = null!;
    private readonly IAdoNetDatabaseConnectionProvider _provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();

    private enum Reads
    {
        OnePass,
        PageThenCount
    }

    // Points 1..250 lie on a 50-wide grid: x = (id - 1) % 50, y = (id - 1) / 50.
    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresStorageMappedFirstPageTotalIntegrationTests));
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.points (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO {{_schema}}.points
                SELECT n, 'point ' || n, ST_SetSRID(ST_MakePoint((n - 1) % 50, (n - 1) / 50), 4326)
                FROM generate_series(1, 250) AS n;
            INSERT INTO {{_schema}}.points VALUES (900, 'no geometry', NULL), (901, 'empty', ST_GeomFromText('POINT EMPTY', 4326));
            CREATE INDEX ON {{_schema}}.points USING gist (geom);
            CREATE TABLE {{_schema}}.repeated_points (id bigint NOT NULL, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO {{_schema}}.repeated_points SELECT id, name, geom FROM {{_schema}}.points;
            INSERT INTO {{_schema}}.repeated_points SELECT id, name || ' again', geom FROM {{_schema}}.points WHERE id IN (3, 120);
            CREATE VIEW {{_schema}}.viewed_points AS SELECT id, name, geom FROM {{_schema}}.points;
            ANALYZE {{_schema}}.points;
            ANALYZE {{_schema}}.repeated_points;
            """);
        var settings = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 1,
            MinPoolSize = 0,
            NoResetOnClose = true,
            MaxAutoPrepare = 20,
            AutoPrepareMinUsages = 1,
            ApplicationName = _schema
        };
        _source = NpgsqlDataSource.Create(settings.ConnectionString);
        _provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await _source.OpenConnectionAsync(call.Arg<CancellationToken>()));
        await using var setup = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SET jit = on; SET max_parallel_workers_per_gather = 2", setup);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        if (_source is not null)
        {
            await _source.DisposeAsync();
        }

        await fixture.DropSchemaAsync(_schema);
    }

    [IntegrationTest]
    public async Task QueryAsync_FilledFirstPage_ReadsPageAndTotalInOneStatement()
    {
        var result = await CreateReader("points", Reads.OnePass).QueryAsync(1, Viewport(49, 2));

        result.TotalCount.Should().Be(150);
        result.HasMoreResults.Should().BeTrue();
        result.Items.Select(item => item.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
        var statements = await PreparedStatementsAsync();
        statements.Should().ContainSingle(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        statements.Should().NotContain(sql => sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal),
            "the total came from the page statement");
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(0, 0, 100)]
    [InlineData(29, 0, 100)]
    [InlineData(49, 1, 100)]
    [InlineData(49, 2, 100)]
    [InlineData(49, 4, 100)]
    [InlineData(49, 4, 1)]
    [InlineData(49, 4, 250)]
    [InlineData(49, 4, 1000)]
    public async Task QueryAsync_Viewport_MatchesPageThenCount(int maxX, int maxY, int limit)
    {
        var query = Viewport(maxX, maxY) with { Limit = limit };

        var expected = await CreateReader("points", Reads.PageThenCount).QueryAsync(1, query);
        var actual = await CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        AssertSameResult(actual, expected);
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryAsync_EmptyViewport_ReturnsNoFeaturesOrTotal()
    {
        var viewport = Viewport(0, 0);
        var query = viewport with
        {
            SpatialFilter = viewport.SpatialFilter!.Value with { EnvelopeMinX = 200, EnvelopeMaxX = 201 }
        };

        var result = await CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        result.Should().Be(QueryResult<Feature>.Empty());
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        statements.Should().NotContain(sql => sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryAsync_SecurityFilterAndProjection_ApplyInsideTheKeyScan()
    {
        var query = Viewport(49, 4) with
        {
            EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [140L]),
            OutFields = ["name"]
        };

        var expected = await CreateReader("points", Reads.PageThenCount).QueryAsync(1, query);
        var actual = await CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        actual.TotalCount.Should().Be(110);
        actual.Items[0].Id.Should().Be(141);
        AssertSameResult(actual, expected);
    }

    [IntegrationTheory]
    [InlineData("repeated_points")]
    [InlineData("viewed_points")]
    public async Task QueryAsync_SourceWithoutUniqueKeyIndex_KeepsPageThenCount(string table)
    {
        var expected = await CreateReader(table, Reads.PageThenCount).QueryAsync(1, Viewport(49, 4));
        var actual = await CreateReader(table, Reads.OnePass).QueryAsync(1, Viewport(49, 4));

        AssertSameResult(actual, expected);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryAsync_MoreMatchesThanTheKeyBudget_FallsBackToPageThenCount()
    {
        var extra = PostgresStorageMappedFeatureReader.MaxFirstPageTotalMatches;
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.points
                SELECT 1000 + n, 'dense ' || n, ST_SetSRID(ST_MakePoint(10.5, 1.5), 4326)
                FROM generate_series(1, {extra}) AS n;
            ANALYZE {_schema}.points;
            """);

        var result = await CreateReader("points", Reads.OnePass).QueryAsync(1, Viewport(49, 4));

        result.TotalCount.Should().Be(250 + extra);
        result.HasMoreResults.Should().BeTrue();
        result.Items.Select(item => item.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        statements.Should().Contain(sql => sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal));
        await AssertSessionRestoredAsync();

        // The over-budget viewport is remembered, so the repeat goes straight to page then count.
        var repeat = await CreateReader("points", Reads.OnePass).QueryAsync(1, Viewport(49, 4));
        AssertSameResult(repeat, result);
    }

    [IntegrationTheory]
    [InlineData("offset")]
    [InlineData("distance")]
    [InlineData("polygon")]
    [InlineData("descending")]
    public async Task QueryAsync_OutsideTheFirstViewportPage_KeepsPageThenCount(string shape)
    {
        var viewport = Viewport(49, 4);
        var query = shape switch
        {
            "offset" => viewport with { Offset = 100 },
            "distance" => viewport with { SpatialFilter = viewport.SpatialFilter!.Value with { ReturnDistance = true } },
            "polygon" => viewport with { SpatialFilter = viewport.SpatialFilter!.Value with { IsSimpleEnvelope = false } },
            _ => viewport with { OrderBy = [new OrderByClause { Field = "id", Ascending = false }] }
        };

        var expected = await CreateReader("points", Reads.PageThenCount).QueryAsync(1, query);
        var actual = await CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        AssertSameResult(actual, expected);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_WideProjection_BuildsOneRecordAfterMasking()
    {
        var aliases = Enumerable.Range(1, 100).Select(index => new MetadataV2Field
        {
            Name = $"Label {index}",
            SourceColumn = "name",
            Type = MetadataV2FieldType.String
        }).ToArray();
        var reader = CreateReader("points", Reads.OnePass, aliases);
        var query = new FeatureQuery { Limit = 1, Offset = 5, EnforcedMaskedFields = ["label 25"] };

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);

        page.HasMoreResults.Should().BeTrue();
        var point = page.Items.Should().ContainSingle().Subject;
        point.Id.Should().Be(6);
        using var attributes = System.Text.Json.JsonDocument.Parse(point.AttributesJson!);
        attributes.RootElement.EnumerateObject().Should().HaveCount(101);
        attributes.RootElement.GetProperty("Label 100").GetString().Should().Be("point 6");
        attributes.RootElement.TryGetProperty("Label 25", out _).Should().BeFalse();
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains("pg_catalog.to_jsonb(", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_DeepPage_SeeksAcrossKeyGapsAndProbesNextRow()
    {
        await SeedDeepPageAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Where = "1=1", OrderBy = [new OrderByClause { Field = "id", Ascending = true }],
            Offset = 10249, Limit = 2
        };

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);
        page.Items.Select(row => row.Id).Should().Equal(29996L, 29998L);
        page.HasMoreResults.Should().BeTrue();
        var last = await reader.QueryGeoServicesRawPointPageAsync(1, query with { Offset = 10251 });
        last.Items.Should().ContainSingle().Which.Id.Should().Be(30000);
        last.HasMoreResults.Should().BeFalse();
        var past = await reader.QueryGeoServicesRawPointPageAsync(1, query with { Offset = 10252 });
        past.Items.Should().BeEmpty();
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains("LIMIT 1 OFFSET", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_DeepPageAfterPrimaryKeyDrop_KeepsDuplicateBoundary()
    {
        await SeedDeepPageAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Offset = 10249, Limit = 2 };
        var original = await reader.QueryGeoServicesRawPointPageAsync(1, query);
        original.Items.Select(row => row.Id).Should().Equal(29996L, 29998L);

        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.points DROP CONSTRAINT points_pkey;
            INSERT INTO {_schema}.points SELECT * FROM {_schema}.points WHERE id = 29994;
            """);

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);
        page.Items.Select(row => row.Id).Should().Equal(29994L, 29996L);
        page.HasMoreResults.Should().BeTrue();
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_FilteredOrDescendingDeepPage_PaginatesAfterFilterAndSort()
    {
        await SeedDeepPageAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Offset = 10000, Limit = 2 };
        var filtered = await reader.QueryGeoServicesRawPointPageAsync(1, query with
        {
            EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [10000L])
        });
        filtered.Items.Should().BeEmpty();
        var descending = await reader.QueryGeoServicesRawPointPageAsync(1, query with
        {
            OrderBy = [new OrderByClause { Field = "id", Ascending = false }]
        });
        descending.Items.Select(row => row.Id).Should().Equal(901L, 900L);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains("LIMIT 1 OFFSET", StringComparison.Ordinal));
    }

    private async Task SeedDeepPageAsync()
    {
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.points
                SELECT 10000 + 2 * n, 'extra ' || n, ST_SetSRID(ST_MakePoint(n, 1), 4326)
                FROM generate_series(1, 10000) AS n;
            """);
    }

    private static void AssertSameResult(QueryResult<Feature> actual, QueryResult<Feature> expected)
    {
        actual.TotalCount.Should().Be(expected.TotalCount);
        actual.HasMoreResults.Should().Be(expected.HasMoreResults);
        actual.Items.Select(item => item.Id).Should().Equal(expected.Items.Select(item => item.Id));
        actual.Items.Select(item => item.Attributes["name"]).Should().Equal(expected.Items.Select(item => item.Attributes["name"]));
        actual.Items.Select(item => Convert.ToHexString(item.Geometry ?? [])).Should()
            .Equal(expected.Items.Select(item => Convert.ToHexString(item.Geometry ?? [])));
    }

    private async Task<List<string>> PreparedStatementsAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT statement FROM pg_prepared_statements", connection);
        await using var results = await command.ExecuteReaderAsync();
        var statements = new List<string>();
        while (await results.ReadAsync())
        {
            statements.Add(results.GetString(0));
        }

        return statements;
    }

    private async Task AssertSessionRestoredAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT current_setting('jit') || ' ' || current_setting('max_parallel_workers_per_gather')", connection);
        (await command.ExecuteScalarAsync()).Should().Be("on 2", "the statement's planner settings end with its batch");
    }

    // Inclusive of the lower-left corner at (0, 0), so the viewport holds (maxX + 1) * (maxY + 1) grid points.
    private static FeatureQuery Viewport(int maxX, int maxY) => new()
    {
        Limit = 100,
        SpatialFilter = new SpatialFilter
        {
            Geometry = new GeometryFactory(new PrecisionModel(), 4326).ToGeometry(new Envelope(-0.5, maxX + 0.5, -0.5, maxY + 0.5)).AsBinary(),
            Srid = 4326,
            IsSimpleEnvelope = true,
            EnvelopeMinX = -0.5,
            EnvelopeMinY = -0.5,
            EnvelopeMaxX = maxX + 0.5,
            EnvelopeMaxY = maxY + 0.5,
            SpatialRelationship = SpatialRelationship.Intersects
        }
    };

    private PostgresStorageMappedFeatureReader CreateReader(
        string table, Reads reads, params MetadataV2Field[] additionalFields) => new(
        _provider,
        new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>()),
        new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "first-page-total", Name = "first-page-total" },
            Spatial = new MetadataV2ObjectSpatial { GeometryType = MetadataV2GeometryType.Point },
            SchemaFields =
            [
                new() { Name = "id", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                new() { Name = "name", Type = MetadataV2FieldType.String },
                .. additionalFields
            ]
        },
        new FeatureStorageMapping(
            table, SchemaName: _schema, PrimaryKeyColumn: "id", GeometryColumn: "geom", StorageSrid: 4326,
            ProviderOptions: new Dictionary<string, string> { [FeatureStorageMapping.SourceBackedOption] = "True" }),
        connection: null, connectionEncryptionService: null,
        preferSerialBoundedSpatialReads: reads == Reads.OnePass ? null : false);
}
