// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Core.Geometries;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Operation(Operations.GetTile)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [InlineData("PointM")]
    [InlineData("MultiLineStringM")]
    [InlineData("MultiPolygonM")]
    public async Task PublishedLayer_WithEmptyMeasure_ServesQueryLowZoomTileAndBuffer(string geometryKind)
    {
        await ReplaceSeedTableWithEmptyMeasureAsync(geometryKind);
        TrackPublishedLayer(await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"EmptyM {geometryKind} {_serviceName}",
            ServiceName = _serviceName,
            GeometryColumn = "geom",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            CreateEditableCopy = true
        }));

        var feature = await QueryFirstFeatureAsync("&returnM=true");
        feature.TryGetProperty("geometry", out var geometry).Should().BeTrue("empty M must not omit geometry");
        geometry.ValueKind.Should().Be(JsonValueKind.Object);

        using var tileResponse = await _client.GetAsync($"/tiles/{_layerId}/0/0/0.mvt");
        tileResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await AssertBufferAggregateSucceedsAsync();
    }

    private async Task ReplaceSeedTableWithEmptyMeasureAsync(string geometryKind)
    {
        var geometry = CreateEmptyMeasureGeometry(geometryKind);
        var ewkb = new GeometryWkbWriter { EmbedsSrid = true, WritesM = true }.Write(geometry);

        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ALTER COLUMN geom TYPE geometry({geometryKind},4326) USING NULL");
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM public.{_tableName} WHERE id > (SELECT MIN(id) FROM public.{_tableName});
            UPDATE public.{_tableName} SET geom = ST_GeomFromEWKB(@ewkb);
            """;
        command.Parameters.AddWithValue("ewkb", ewkb);
        await command.ExecuteNonQueryAsync();
    }

    private async Task AssertBufferAggregateSucceedsAsync()
    {
        var pool = new DefaultObjectPoolProvider().CreateStringBuilderPool();
        var queryBuilder = new FeatureQueryBuilder(pool, new GeometryProcessor(), _fixture.CurrentSchema);
        var query = queryBuilder.BuildBufferAggregateQuery(
            _layerId!.Value,
            new FeatureQuery { SpatialReferenceSrid = 4326 },
            new BufferAggregateQuery
            {
                Distance = 100d,
                Unit = DistanceUnit.Meters,
                Dissolve = false,
                MaxInputFeatures = 10
            });

        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        command.Parameters.AddWithValue(_layerId!.Value);
        for (var i = 0; i < query.WhereParameters.Count; i++)
        {
            command.Parameters.AddWithValue(query.WhereParameters[i] ?? DBNull.Value);
        }

        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue("buffer query should return the feature with empty M");
        reader.GetString(reader.GetOrdinal("bufferGeometry")).Should().Contain("Polygon");
    }

    private static NtsGeometry CreateEmptyMeasureGeometry(string geometryKind)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        return geometryKind switch
        {
            "PointM" => factory.CreatePoint(new CoordinateM(-157.85, 21.30, double.NaN)),
            "MultiLineStringM" => factory.CreateMultiLineString(
            [
                factory.CreateLineString(
                [
                    new CoordinateM(-157.85, 21.30, 10d),
                    new CoordinateM(-157.84, 21.31, double.NaN),
                    new CoordinateM(-157.83, 21.32, 20d)
                ])
            ]),
            "MultiPolygonM" => factory.CreateMultiPolygon(
            [
                factory.CreatePolygon(
                [
                    new CoordinateM(-157.85, 21.30, 5d),
                    new CoordinateM(-157.84, 21.30, double.NaN),
                    new CoordinateM(-157.84, 21.31, 7d),
                    new CoordinateM(-157.85, 21.31, double.NaN),
                    new CoordinateM(-157.85, 21.30, 5d)
                ])
            ]),
            _ => throw new ArgumentOutOfRangeException(nameof(geometryKind), geometryKind, null)
        };
    }
}
