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

    private async Task<JsonElement> DiscoverTableAsync(string table)
    {
        using var discovery = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/connections/{_connectionId}/tables"));
        return discovery.RootElement.GetProperty("tables").EnumerateArray()
            .Single(item => item.GetProperty("schema").GetString() == "public" && item.GetProperty("table").GetString() == table)
            .Clone();
    }

    private PublishLayerRequest SourceRelationRequest(string relation, string? namedKey) => new()
    {
        Schema = "public",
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

    private static string SourceRelationDdl(string relationKind, string relation) => relationKind switch
    {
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

    private static string DropSourceRelationDdl(string relationKind, string relation) => relationKind.Contains("TABLE", StringComparison.Ordinal)
        ? $"DROP TABLE IF EXISTS public.{relation};"
        : $"DROP {relationKind} IF EXISTS public.{relation}; DROP TABLE IF EXISTS public.{relation}_base;";
}
