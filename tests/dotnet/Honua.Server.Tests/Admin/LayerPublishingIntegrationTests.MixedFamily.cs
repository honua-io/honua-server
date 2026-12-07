// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishMixedGeometry_ChosenFamily_ServesOnlyThatFamily()
    {
        var table = $"mixed_family_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Geometry, 4326));
                INSERT INTO public.{table} (id, name, geom) VALUES
                    (1, 'point', ST_SetSRID(ST_Point(1, 2), 4326)),
                    (2, 'line', ST_SetSRID(ST_MakeLine(ST_Point(0, 0), ST_Point(3, 4)), 4326)),
                    (3, 'empty', NULL),
                    (4, 'lines', ST_GeomFromText('MULTILINESTRING((5 5, 6 6), (7 7, 8 8))', 4326));
                """);

            await PublishMixedFamilyAndAssertFeaturesAsync(MixedFamilyRequest(table, "Point"), "Point", ["point"]);
            await PublishMixedFamilyAndAssertFeaturesAsync(
                MixedFamilyRequest(table, "LineString"), "MultiLineString", ["line", "lines"]);

            var repeated = await PostPublishLayerAsync(MixedFamilyRequest(table, "Point"));
            repeated.StatusCode.Should().Be(HttpStatusCode.Conflict, repeated.Payload);

            var rejected = await PostPublishLayerAsync(MixedFamilyRequest(table, "Polygon"));
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            rejected.Payload.Should().Contain("no Polygon geometries");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}__honua_pt;
                DROP VIEW IF EXISTS public.{table}__honua_ln;
                DROP VIEW IF EXISTS public.{table}__honua_pg;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task RefreshSourceTable_FamilyViewDropped_RefreshesTheOtherLayerAndReportsTheDroppedOne()
    {
        var table = $"mixed_family_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(Geometry, 4326));
                INSERT INTO public.{table} (id, name, geom) VALUES
                    (1, 'point', ST_SetSRID(ST_Point(1, 2), 4326)),
                    (2, 'line', ST_SetSRID(ST_MakeLine(ST_Point(0, 0), ST_Point(3, 4)), 4326));
                """);
            var points = await PublishLayerAsync(MixedFamilyRequest(table, "Point"));
            var lines = await PublishLayerAsync(MixedFamilyRequest(table, "LineString"));
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW public.{table}__honua_ln;
                INSERT INTO public.{table} (id, name, geom) VALUES (3, 'second point', ST_SetSRID(ST_Point(5, 6), 4326));
                """);

            await using var scope = _fixture.Services.CreateAsyncScope();
            var refresh = () => scope.ServiceProvider.GetRequiredService<ILayerPublishingService>()
                .RefreshMaterializedFeaturesForSourceTableAsync(_fixture.Postgres.ConnectionString, "public", table);

            var partial = (await refresh.Should().ThrowAsync<SnapshotRefreshIncompleteException>()).Which;
            partial.Committed.Should().ContainSingle().Which.StorageLayerId.Should().Be(points.StorageLayerId);
            partial.InnerException.Should().BeOfType<LayerPublishingException>()
                .Which.LayerId.Should().Be(lines.StorageLayerId);
            (await GetCanonicalSnapshotCountAsync(points.StorageLayerId)).Should().Be(2);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}__honua_pt;
                DROP VIEW IF EXISTS public.{table}__honua_ln;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.GetMetadata)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishGenericGeometryColumn_OnlyPolygonsWithoutGeometryType_PublishesAsEsriPolygon()
    {
        var table = $"generic_poly_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Geometry, 4326));
                INSERT INTO public.{table} (id, name, geom) VALUES
                    (1, 'parcel-a', ST_GeomFromText('POLYGON((0 0, 1 0, 1 1, 0 1, 0 0))', 4326)),
                    (2, 'parcel-b', ST_GeomFromText('POLYGON((2 2, 3 2, 3 3, 2 3, 2 2))', 4326));
                """);

            var request = new PublishLayerRequest
            {
                Schema = "public",
                Table = table,
                LayerName = "Generic Polygons",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                GeometryType = null,
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNameFields,
                Enabled = true
            };

            var published = await PublishLayerAsync(request);
            TrackPublishedLayer(published);
            published.GeometryType.Should().Be("Polygon");

            using var featureMetadata = await GetGeometryJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
            featureMetadata.RootElement.GetProperty("geometryType").GetString().Should().Be("esriGeometryPolygon");

            using var items = JsonDocument.Parse(await ReadOgcItemsAsync("limit=10"));
            var features = items.RootElement.GetProperty("features").EnumerateArray().ToList();
            features.Should().HaveCount(2);
            features.Select(f => f.GetProperty("geometry").GetProperty("type").GetString())
                .Should().OnlyContain(t => t == "Polygon");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP VIEW IF EXISTS public.{table}__honua_pg;
                DROP TABLE IF EXISTS public.{table};
                """);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishGenericGeometryColumn_MixedOrNullOnlyWithoutGeometryType_RefusesAndNamesGeometryType()
    {
        var mixedTable = $"generic_mixed_{Guid.NewGuid():N}";
        var nullOnlyTable = $"generic_nulls_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{mixedTable} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Geometry, 4326));
                INSERT INTO public.{mixedTable} (id, name, geom) VALUES
                    (1, 'point', ST_SetSRID(ST_Point(1, 2), 4326)),
                    (2, 'poly', ST_GeomFromText('POLYGON((0 0, 1 0, 1 1, 0 1, 0 0))', 4326));

                CREATE TABLE public.{nullOnlyTable} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Geometry, 4326));
                INSERT INTO public.{nullOnlyTable} (id, name, geom) VALUES (1, 'empty', NULL);
                """);

            var mixedRequest = new PublishLayerRequest
            {
                Schema = "public",
                Table = mixedTable,
                LayerName = "Generic Mixed",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                GeometryType = null,
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNameFields,
                Enabled = true
            };
            var mixedResponse = await PostPublishLayerAsync(mixedRequest);
            mixedResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            mixedResponse.Payload.Should().Contain("mixed-geometry").And.Contain("geometryType");

            var nullOnlyResponse = await PostPublishLayerAsync(mixedRequest with
            {
                Table = nullOnlyTable,
                LayerName = "Generic Null Only"
            });
            nullOnlyResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            nullOnlyResponse.Payload.Should().Contain("geometryType");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                DROP TABLE IF EXISTS public.{mixedTable};
                DROP TABLE IF EXISTS public.{nullOnlyTable};
                """);
        }
    }

    private PublishLayerRequest MixedFamilyRequest(string table, string family) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = $"Mixed {family}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = family,
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNameFields,
        Enabled = true
    };

    // A family with any multi-part row declares the Multi type.
    private async Task PublishMixedFamilyAndAssertFeaturesAsync(
        PublishLayerRequest request, string declaredType, string[] names)
    {
        var family = request.GeometryType!;
        var layer = await PublishLayerAsync(request);
        _layerId = layer.StorageLayerId;
        layer.GeometryType.Should().Be(declaredType);

        using var items = JsonDocument.Parse(await ReadOgcItemsAsync("limit=10"));
        var features = items.RootElement.GetProperty("features").EnumerateArray().ToList();
        features.Select(feature => feature.GetProperty("properties").GetProperty("name").GetString())
            .Should().BeEquivalentTo(names);
        features.Select(feature => feature.GetProperty("geometry").GetProperty("type").GetString())
            .Should().OnlyContain(type => type!.EndsWith(family, StringComparison.Ordinal));
    }
}
