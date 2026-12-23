// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData("VIEW", "id")]
    [InlineData("MATERIALIZED VIEW", null)]
    [InlineData("PARTITIONED TABLE", null)]
    [InlineData("TABLE WITHOUT PRIMARY KEY", null)]
    [InlineData("UNLOGGED TABLE", null)]
    [InlineData("PARTITION CHILD", null)]
    [InlineData("FOREIGN TABLE", "id")]
    [Protocol(TestProtocols.Admin, TestProtocols.OgcApiFeatures)]
    [Operation(Operations.Query)]
    [Operation(Operations.Create)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishSourceRelation_EachDiscoveredRelationKind_ListsColumnsPublishesAndServesFeatures(
        string relationKind, string? namedKey)
    {
        var relation = $"relation_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(SourceRelationDdl(relationKind, relation));

            var discovered = await DiscoverTableAsync(relation);
            discovered.GetProperty("columns").EnumerateArray()
                .Select(column => column.GetProperty("name").GetString())
                .Should().Equal("id", "name");

            var layer = await PublishLayerAsync(SourceRelationRequest(relation, namedKey));
            TrackPublishedLayer(layer);

            if (relationKind is "VIEW" or "MATERIALIZED VIEW")
            {
                var snapshot = _fixture.GetCurrentV2GraphSnapshot();
                snapshot.Graph.StorageBindings
                    .Single(binding => binding.StorageLayerId == layer.LayerId)
                    .StorageType.Should().Be(Honua.Core.Features.Metadata.Domain.V2.MetadataV2StorageType.SqlView);
            }

            using var items = JsonDocument.Parse(await ReadOgcItemsAsync("limit=10"));
            items.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("properties").GetProperty("name").GetString())
                .Should().Equal("first");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(DropSourceRelationDdl(relationKind, relation));
        }
    }

    // protects=a layer published over a database view is read and filtered through WFS; fails_when=a row, an attribute or a coordinate of the view is missing or wrong, or a filter is ignored; no_claim=edits through a view
    [IntegrationTheory]
    [InlineData("VIEW", "id")]
    [InlineData("MATERIALIZED VIEW", null)]
    [Protocol(TestProtocols.Wfs20)]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_LayerPublishedOverAView_ReturnsTheViewsRows(string relationKind, string? namedKey)
    {
        var relation = $"relation_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(SourceRelationDdl(relationKind, relation));
            TrackPublishedLayer(await PublishLayerAsync(SourceRelationRequest(relation, namedKey)));

            using var everything = JsonDocument.Parse(await ReadWfsGeoJsonAsync(relation, string.Empty));
            var feature = everything.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
            feature.GetProperty("properties").GetProperty("name").GetString().Should().Be("first");
            feature.GetProperty("geometry").GetProperty("coordinates").EnumerateArray()
                .Select(static ordinate => ordinate.GetDouble()).Should().Equal(1, 1);

            using var elsewhere = JsonDocument.Parse(await ReadWfsGeoJsonAsync(relation, "&CQL_FILTER=name='absent'"));
            elsewhere.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(DropSourceRelationDdl(relationKind, relation));
        }
    }

    private async Task<string> ReadWfsGeoJsonAsync(string relation, string filter)
    {
        using var response = await _client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={_serviceName}:Relation_{relation}&OUTPUTFORMAT=application/json{filter}");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        return payload;
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishView_WithoutIntegerKey_IsRejectedWithValidationError()
    {
        var relation = $"relation_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{relation}_base (code text PRIMARY KEY, name text, geom geometry(Point, 4326));
                INSERT INTO public.{relation}_base VALUES ('a', 'first', ST_SetSRID(ST_Point(1, 1), 4326));
                CREATE VIEW public.{relation} AS SELECT code, name, geom FROM public.{relation}_base;
                """);

            var (status, payload) = await PostPublishLayerAsync(SourceRelationRequest(relation, "code"));

            status.Should().Be(HttpStatusCode.BadRequest, payload);
            payload.Should().Contain("integer");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(DropSourceRelationDdl("VIEW", relation));
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishMaterializedView_WithEditCapabilities_IsRefusedWithReadOnlyReason()
    {
        var relation = $"relation_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(SourceRelationDdl("MATERIALIZED VIEW", relation));

            var (status, payload) = await PostPublishLayerAsync(new PublishLayerRequest
            {
                Schema = "public",
                Table = relation,
                LayerName = $"Editable {relation}",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                StorageMode = "source",
                Capabilities = ["Query", "Create", "Update"]
            });

            status.Should().Be(HttpStatusCode.BadRequest, payload);
            payload.Should().Contain("cannot be edited");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(DropSourceRelationDdl("MATERIALIZED VIEW", relation));
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Query)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task DiscoverTables_SpatialTableInASchemaOutsideOperationalSchemas_ReportsTheHiddenSchema()
    {
        var schema = $"hidden_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE SCHEMA {schema};
                CREATE TABLE {schema}.parcels (id integer PRIMARY KEY, geom geometry(Point, 4326));
                """);

            using var discovery = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/connections/{_connectionId}/tables"));

            discovery.RootElement.GetProperty("hiddenSchemas").EnumerateArray()
                .Select(item => item.GetString()).Should().Contain(schema);
            discovery.RootElement.GetProperty("hiddenSchemasReason").GetString().Should().Contain("Database:OperationalSchemas");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP SCHEMA IF EXISTS {schema} CASCADE;");
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Admin)]
    [Operation(Operations.Create)]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishTemporaryTable_IsNeitherListedNorPublishable()
    {
        var relation = $"relation_{Guid.NewGuid():N}";
        await using var session = await _fixture.Postgres.GetConnectionAsync();
        await using var create = session.CreateCommand();
        create.CommandText = $"CREATE TEMPORARY TABLE {relation} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326)); SELECT pg_my_temp_schema()::regnamespace::text;";
        var temporarySchema = (string)(await create.ExecuteScalarAsync())!;

        using var discovery = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/connections/{_connectionId}/tables"));
        discovery.RootElement.GetProperty("tables").EnumerateArray()
            .Select(item => item.GetProperty("table").GetString()).Should().NotContain(relation);

        var (status, payload) = await PostPublishLayerAsync(SourceRelationRequest(relation, null, temporarySchema));

        status.Should().Be(HttpStatusCode.BadRequest, payload);
        payload.Should().Contain("reserved");
    }

    private async Task<JsonElement> DiscoverTableAsync(string table)
    {
        using var discovery = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/connections/{_connectionId}/tables"));
        return discovery.RootElement.GetProperty("tables").EnumerateArray()
            .Single(item => item.GetProperty("schema").GetString() == "public" && item.GetProperty("table").GetString() == table)
            .Clone();
    }

    private PublishLayerRequest SourceRelationRequest(string relation, string? namedKey, string schema = "public") => new()
    {
        Schema = schema,
        Table = relation,
        LayerName = $"Relation {relation}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = namedKey,
        StorageMode = "source",
        Enabled = true
    };

    private string SourceRelationDdl(string relationKind, string relation) => relationKind switch
    {
        "UNLOGGED TABLE" => $"""
            CREATE UNLOGGED TABLE public.{relation} (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
            INSERT INTO public.{relation} VALUES (1, 'first', ST_SetSRID(ST_Point(1, 1), 4326));
            """,
        "PARTITION CHILD" => $"""
            CREATE TABLE public.{relation}_parent (id integer, name text, geom geometry(Point, 4326), PRIMARY KEY (id))
                PARTITION BY RANGE (id);
            CREATE TABLE public.{relation} PARTITION OF public.{relation}_parent FOR VALUES FROM (0) TO (1000);
            INSERT INTO public.{relation}_parent VALUES (1, 'first', ST_SetSRID(ST_Point(1, 1), 4326));
            """,
        "FOREIGN TABLE" => LoopbackForeignTableDdl(relation),
        "PARTITIONED TABLE" => $"""
            CREATE TABLE public.{relation} (id integer, name text, geom geometry(Point, 4326), PRIMARY KEY (id))
                PARTITION BY RANGE (id);
            CREATE TABLE public.{relation}_low PARTITION OF public.{relation} FOR VALUES FROM (0) TO (1000);
            INSERT INTO public.{relation} VALUES (1, 'first', ST_SetSRID(ST_Point(1, 1), 4326));
            """,
        "TABLE WITHOUT PRIMARY KEY" => $"""
            CREATE TABLE public.{relation} (id integer NOT NULL, name text UNIQUE, geom geometry(Point, 4326));
            INSERT INTO public.{relation} VALUES (1, 'first', ST_SetSRID(ST_Point(1, 1), 4326));
            """,
        _ => $"""
            CREATE TABLE public.{relation}_base (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
            INSERT INTO public.{relation}_base VALUES (1, 'first', ST_SetSRID(ST_Point(1, 1), 4326));
            CREATE {relationKind} public.{relation} AS SELECT id, name, geom FROM public.{relation}_base;
            {(relationKind == "MATERIALIZED VIEW" ? $"CREATE UNIQUE INDEX ON public.{relation} (id);" : string.Empty)}
            """,
    };

    private static string DropSourceRelationDdl(string relationKind, string relation) => relationKind switch
    {
        "PARTITION CHILD" => $"DROP TABLE IF EXISTS public.{relation}_parent;",
        "FOREIGN TABLE" => $"DROP SERVER IF EXISTS {relation}_loopback CASCADE; DROP TABLE IF EXISTS public.{relation}_base;",
        _ when relationKind.Contains("TABLE", StringComparison.Ordinal) => $"DROP TABLE IF EXISTS public.{relation};",
        _ => $"DROP {relationKind} IF EXISTS public.{relation}; DROP TABLE IF EXISTS public.{relation}_base;",
    };

    // A foreign table over this same database, reached through postgres_fdw with the test login.
    private string LoopbackForeignTableDdl(string relation)
    {
        var login = new Npgsql.NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString);
        return $"""
            CREATE EXTENSION IF NOT EXISTS postgres_fdw;
            CREATE TABLE public.{relation}_base (id integer PRIMARY KEY, name text, geom geometry(Point, 4326));
            INSERT INTO public.{relation}_base VALUES (1, 'first', ST_SetSRID(ST_Point(1, 1), 4326));
            DO $loopback$ BEGIN
                EXECUTE format('CREATE SERVER %I FOREIGN DATA WRAPPER postgres_fdw OPTIONS (host %L, port %L, dbname %L)',
                    '{relation}_loopback', 'localhost', current_setting('port'), current_database());
            END $loopback$;
            CREATE USER MAPPING FOR CURRENT_USER SERVER {relation}_loopback OPTIONS (user '{SqlLiteral(login.Username)}', password '{SqlLiteral(login.Password)}');
            CREATE FOREIGN TABLE public.{relation} (id integer, name text, geom geometry(Point, 4326))
                SERVER {relation}_loopback OPTIONS (schema_name 'public', table_name '{relation}_base');
            """;
    }

    private static string? SqlLiteral(string? value) => value?.Replace("'", "''", StringComparison.Ordinal);
}
