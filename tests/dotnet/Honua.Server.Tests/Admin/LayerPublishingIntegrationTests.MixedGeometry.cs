// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /api/v1/admin/connections/{id}/tables")]
    public async Task PublishLayer_MixedGeometryChosenType_ServesOnlyThatFamily()
    {
        var mixedTable = $"layer_mixfam_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{mixedTable} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Geometry, 4326)
                );

                INSERT INTO public.{mixedTable} (id, name, geom)
                VALUES
                    (1, 'point', ST_SetSRID(ST_Point(0, 0), 4326)),
                    (2, 'line', ST_SetSRID(ST_MakeLine(ST_Point(10, 10), ST_Point(11, 11)), 4326)),
                    (3, 'poly', ST_SetSRID(ST_GeomFromText('POLYGON((20 20, 21 20, 21 21, 20 20))', 4326), 4326)),
                    (4, 'empty', NULL);
                """);

            var rejected = await PostPublishLayerAsync(MixedFamilyRequest(mixedTable, null, "Untyped"));
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            rejected.Payload.Should().Contain("mixed-geometry");

            var validated = await ValidateTableForPublishAsync(new ValidateTablePublishRequest
            {
                Schema = _schema,
                Table = mixedTable,
                LayerName = "Points",
                ServiceName = _serviceName,
                TargetSrid = 4326,
                GeometryColumn = "geom",
                GeometryType = "Point",
                PrimaryKey = "id",
                Fields = _idNameFields
            });
            validated.IsValid.Should().BeTrue();
            validated.Checks.Should().Contain(check =>
                check.Code == "mixed-geometry" && check.Severity == "warning");

            var points = await PublishLayerAsync(MixedFamilyRequest(mixedTable, "Point", "Points"));
            points.GeometryType.Should().Be("Point");
            using (var pointMetadata = await GetGeometryJsonAsync($"/ogc/features/collections/{points.LayerId}?f=json"))
            {
                pointMetadata.RootElement.GetProperty("geometryType").GetString().Should().Be("Point");
            }

            await AssertCollectionFeatureAsync(points.LayerId, "Point", "point");
            await AssertLayerExtentAsync(points.LayerId, 0d, 0d, 0d, 0d);

            var lines = await PublishLayerAsync(MixedFamilyRequest(mixedTable, "LineString", "Lines"));
            lines.LayerId.Should().NotBe(points.LayerId);
            await AssertCollectionFeatureAsync(lines.LayerId, "LineString", "line");

            var duplicate = await PostPublishLayerAsync(MixedFamilyRequest(mixedTable, "Point", "Points again"));
            duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);

            var missing = await PostPublishLayerAsync(MixedFamilyRequest(mixedTable, "MultiPoint", "Multipoints"));
            missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            missing.Payload.Should().Contain("geometry-type-empty");

            using var discovery = await GetGeometryJsonAsync($"/api/v1/admin/connections/{_connectionId}/tables");
            discovery.RootElement.GetRawText().Should().NotContain("honua_mix_");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{mixedTable} CASCADE;");
        }
    }

    private PublishLayerRequest MixedFamilyRequest(string table, string? geometryType, string layerName) => new()
    {
        Schema = _schema,
        Table = table,
        LayerName = layerName,
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = geometryType,
        Srid = 4326,
        PrimaryKey = "id",
        Fields = _idNameFields,
        Enabled = true
    };

    private async Task AssertCollectionFeatureAsync(int layerId, string geometryType, string name)
    {
        var response = await _client.GetAsync($"/ogc/features/collections/{layerId}/items?f=json&limit=10");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        var features = document.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);
        features[0].GetProperty("geometry").GetProperty("type").GetString().Should().Be(geometryType);
        features[0].GetProperty("properties").GetProperty("name").GetString().Should().Be(name);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishLayer_GenericColumnWithOneFamily_PublishesTheTableItself()
    {
        var pointTable = $"layer_onefam_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{pointTable} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(Geometry, 4326)
                );

                INSERT INTO public.{pointTable} (id, name, geom)
                VALUES
                    (1, 'point', ST_SetSRID(ST_Point(0, 0), 4326)),
                    (2, 'empty', NULL);
                """);

            var points = await PublishLayerAsync(MixedFamilyRequest(pointTable, "Point", "Points"));
            points.GeometryType.Should().Be("Point");

            await using var connection = await _fixture.Postgres.GetConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT table_name FROM honua.layers WHERE layer_id = @layerId";
            command.Parameters.AddWithValue("layerId", points.LayerId);
            var storageTable = (string?)await command.ExecuteScalarAsync();
            storageTable.Should().Be(pointTable, "a generic column holding one family publishes the table, not a filtered view");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{pointTable} CASCADE;");
        }
    }
}
