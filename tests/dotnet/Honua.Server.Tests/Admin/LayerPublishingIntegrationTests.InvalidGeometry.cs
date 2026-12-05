// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

// A table with an invalid row publishes: the check names the row and its PostGIS reason and says what happens to
// it. A source-backed layer serves it as stored; a managed or editable copy stores it repaired, as the multi type.
public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    public async Task ValidateTableForPublish_SourceBackedWithAnInvalidRow_WarnsWithItsKeyAndReason()
    {
        var table = await CreateTableWithBowTieAsync();
        try
        {
            var result = await ValidateTableForPublishAsync(new ValidateTablePublishRequest
            {
                Schema = _schema,
                Table = table,
                LayerName = $"Layer {table}",
                ServiceName = _serviceName,
                TargetSrid = 4326,
                GeometryColumn = "geom",
                PrimaryKey = "id",
                Fields = _idNameFields
            });

            result.IsValid.Should().BeTrue();
            result.InvalidGeometryCount.Should().Be(1);
            result.Checks.Should().ContainSingle(check => check.Code == "invalid-geometries")
                .Which.Should().Match<TablePublishValidationCheck>(check =>
                    check.Severity == "warning"
                    && check.Actual == "1"
                    && check.Message.Contains("7: Self-intersection", StringComparison.Ordinal)
                    && check.Message.Contains("serves them as stored", StringComparison.Ordinal));
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/connections/{id}/tables/validate")]
    public async Task ValidateTableForPublish_ManagedStorageWithAnInvalidRow_SaysItIsStoredRepaired()
    {
        var table = await CreateTableWithBowTieAsync();
        try
        {
            var result = await ValidateTableForPublishAsync(new ValidateTablePublishRequest
            {
                Schema = _schema,
                Table = table,
                LayerName = $"Layer {table}",
                ServiceName = _serviceName,
                TargetSrid = 4326,
                GeometryColumn = "geom",
                PrimaryKey = "id",
                Fields = _idNameFields,
                StorageMode = "managed"
            });

            result.Checks.Should().ContainSingle(check => check.Code == "invalid-geometries")
                .Which.Message.Should().Contain("stores them repaired").And.NotContain("serves them as stored");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishEditableCopy_WithAnInvalidRow_StoresItRepaired()
    {
        var table = await CreateTableWithBowTieAsync();
        try
        {
            using var body = System.Net.Http.Json.JsonContent.Create(new PublishLayerRequest
            {
                Schema = _schema,
                Table = table,
                LayerName = $"Repaired {table}",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                GeometryType = "Polygon",
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNameFields,
                CreateEditableCopy = true
            }, options: _jsonOptions);
            using var response = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers", body);
            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
            using var created = JsonDocument.Parse(payload);
            var data = created.RootElement.GetProperty("data");
            _layerId = data.GetProperty("storageLayerId").GetInt32();
            var invalidGeometryCheck = data.GetProperty("invalidGeometryCheck");
            invalidGeometryCheck.GetProperty("code").GetString().Should().Be("invalid-geometries");
            invalidGeometryCheck.GetProperty("message").GetString().Should()
                .Contain("7: Self-intersection").And.Contain("stores them repaired");

            using var query = JsonDocument.Parse(await _client.GetStringAsync(
                $"/rest/services/{_serviceName}/FeatureServer/{data.GetProperty("serviceLayerIndex").GetInt32()}/query?f=json&where=1%3D1&outFields=*"));
            query.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("geometry").GetProperty("rings").GetArrayLength())
                .Order()
                .Should().Equal(1, 2);

            data.GetProperty("geometryType").GetString().Should().Be("MultiPolygon");
            using var collection = JsonDocument.Parse(await _client.GetStringAsync($"/ogc/features/collections/{_layerId}?f=json"));
            collection.RootElement.GetProperty("geometryType").GetString().Should().Be("MultiPolygon");
            using var items = JsonDocument.Parse(await _client.GetStringAsync($"/ogc/features/collections/{_layerId}/items?f=json"));
            items.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("geometry").GetProperty("type").GetString())
                .Should().Equal("MultiPolygon", "MultiPolygon");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishEditableCopy_WithALineThatCollapses_StoresOnlyMultiLineStrings()
    {
        var table = $"layer_collapsedline_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(LineString, 4326) NOT NULL);
            INSERT INTO public.{table} (id, name, geom) VALUES
                (1, 'Road', ST_GeomFromText('LINESTRING(0 0, 1 1)', 4326)),
                (7, 'Collapsed', ST_GeomFromText('LINESTRING(2 2, 2 2)', 4326));
            """);
        try
        {
            using var body = System.Net.Http.Json.JsonContent.Create(new PublishLayerRequest
            {
                Schema = _schema,
                Table = table,
                LayerName = $"Lines {table}",
                ServiceName = _serviceName,
                GeometryColumn = "geom",
                GeometryType = "LineString",
                Srid = 4326,
                PrimaryKey = "id",
                Fields = _idNameFields,
                CreateEditableCopy = true
            }, options: _jsonOptions);
            using var response = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers", body);
            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Created, payload);
            using var created = JsonDocument.Parse(payload);
            var data = created.RootElement.GetProperty("data");
            _layerId = data.GetProperty("storageLayerId").GetInt32();

            data.GetProperty("geometryType").GetString().Should().Be("MultiLineString");
            using var items = JsonDocument.Parse(await _client.GetStringAsync($"/ogc/features/collections/{_layerId}/items?f=json"));
            items.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("geometry"))
                .Where(geometry => geometry.ValueKind == JsonValueKind.Object)
                .Select(geometry => geometry.GetProperty("type").GetString())
                .Should().OnlyContain(type => type == "MultiLineString");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private async Task<string> CreateTableWithBowTieAsync()
    {
        var table = $"layer_invalidgeom_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(Polygon, 4326) NOT NULL
            );

            INSERT INTO public.{table} (id, name, geom) VALUES
                (1, 'Square', ST_GeomFromText('POLYGON((0 0, 0 1, 1 1, 1 0, 0 0))', 4326)),
                (7, 'Bow tie', ST_GeomFromText('POLYGON((0 0, 1 1, 1 0, 0 1, 0 0))', 4326));
            """);
        return table;
    }
}
