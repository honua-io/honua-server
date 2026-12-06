// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const double SquareWest = -157.9;
    private const double SquareSouth = 21.3;
    private const double SquareEast = -157.8;
    private const double SquareNorth = 21.4;
    private const double MercatorTolerance = 0.01;

    [IntegrationTheory]
    [InlineData(new[] { 3857, 26904, 4326 })]
    [InlineData(new[] { 4326, 3857, 26904 })]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task PublishTablesOfDifferentSrids_OneService_EveryLayerServesTheAdvertisedSrid(int[] tableSrids)
    {
        var tables = tableSrids.Select(srid => $"mixed_srid_{srid}_{Guid.NewGuid():N}").ToArray();
        try
        {
            var layers = new List<PublishedLayerSummary>();
            for (var index = 0; index < tableSrids.Length; index++)
            {
                await CreateSquareTableAsync(tables[index], tableSrids[index]);
                layers.Add(await PublishLayerAsync(SquareLayerRequest(tables[index], tableSrids[index])));
            }

            TrackPublishedLayer(layers[0]);
            var square = ServedSquare.In(tableSrids[0]);
            foreach (var layer in layers)
            {
                await AssertLayerCoordinatesAsync(layer.ServiceLayerIndex!.Value, square);
                await AssertLayerSpatialFiltersAsync(layer, square);
            }
        }
        finally
        {
            foreach (var table in tables)
            {
                await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
            }
        }
    }

    private async Task AssertLayerCoordinatesAsync(int layerIndex, ServedSquare square)
    {
        var because = $"layer {layerIndex} in a service of SRID {square.Srid}";
        using (var query = await GetJsonAsync(FeatureServerQuery(layerIndex, "where=1%3D1&outFields=id")))
        {
            query.RootElement.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(square.Srid, because);
            var ring = query.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("rings")[0];
            var xs = ring.EnumerateArray().Select(vertex => vertex[0].GetDouble()).ToArray();
            var ys = ring.EnumerateArray().Select(vertex => vertex[1].GetDouble()).ToArray();
            xs.Min().Should().BeApproximately(square.West, square.Tolerance, because);
            ys.Max().Should().BeApproximately(square.North, square.Tolerance, because);
        }

        using (var extent = await GetJsonAsync(FeatureServerQuery(layerIndex, "where=1%3D1&returnExtentOnly=true")))
        {
            AssertExtent(extent.RootElement.GetProperty("extent"), square, because);
        }

        using (var metadata = await GetJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{layerIndex}?f=json"))
        {
            AssertExtent(metadata.RootElement.GetProperty("extent"), square, because);
        }
    }

    private async Task AssertLayerSpatialFiltersAsync(PublishedLayerSummary layer, ServedSquare square)
    {
        var layerIndex = layer.ServiceLayerIndex!.Value;
        var because = $"layer {layerIndex} in a service of SRID {square.Srid}";
        var envelope = string.Create(
            CultureInfo.InvariantCulture,
            $"{(square.West + square.East) / 2},{(square.South + square.North) / 2},{square.East},{square.North}");
        using (var filtered = await GetJsonAsync(FeatureServerQuery(
            layerIndex,
            $"where=1%3D1&returnCountOnly=true&geometryType=esriGeometryEnvelope&geometry={envelope}")))
        {
            filtered.RootElement.GetProperty("count").GetInt32().Should().Be(1, because);
        }

        var cql = Uri.EscapeDataString(
            "S_INTERSECTS(geom,POLYGON((-157.86 21.33,-157.84 21.33,-157.84 21.37,-157.86 21.37,-157.86 21.33)))");
        using var items = await GetJsonAsync(
            $"/ogc/features/collections/{layer.StorageLayerId}/items?f=json&filter-lang=cql2-text&filter={cql}");
        items.RootElement.GetProperty("features").GetArrayLength().Should().Be(1, because);
    }

    // A layer stored in another SRID reports the transformed outline of its stored bounding box: it
    // contains the square and exceeds it by a small fraction of the square's side.
    private static void AssertExtent(JsonElement extent, ServedSquare square, string because)
    {
        var slack = Math.Max(square.Tolerance, (square.East - square.West) * 0.02);
        extent.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(square.Srid, because);
        extent.GetProperty("xmin").GetDouble().Should().BeInRange(square.West - slack, square.West + square.Tolerance, because);
        extent.GetProperty("ymin").GetDouble().Should().BeInRange(square.South - slack, square.South + square.Tolerance, because);
        extent.GetProperty("xmax").GetDouble().Should().BeInRange(square.East - square.Tolerance, square.East + slack, because);
        extent.GetProperty("ymax").GetDouble().Should().BeInRange(square.North - square.Tolerance, square.North + slack, because);
    }

    // The test square's corners as a service of the given SRID serves them.
    private sealed record ServedSquare(int Srid, (double X, double Y) SouthWest, (double X, double Y) NorthEast)
    {
        public double West => SouthWest.X;

        public double South => SouthWest.Y;

        public double East => NorthEast.X;

        public double North => NorthEast.Y;

        public double Tolerance => Srid == 4326 ? 0.000001 : MercatorTolerance;

        public static ServedSquare In(int srid)
            => new(srid, ProjectFromWgs84(SquareWest, SquareSouth, srid), ProjectFromWgs84(SquareEast, SquareNorth, srid));
    }

    private static (double X, double Y) ProjectFromWgs84(double longitude, double latitude, int srid)
    {
        if (srid == 4326)
        {
            return (longitude, latitude);
        }

        const double radius = 6378137.0;
        var x = radius * longitude * Math.PI / 180.0;
        var y = radius * Math.Log(Math.Tan((Math.PI / 4.0) + (latitude * Math.PI / 360.0)));
        return (x, y);
    }

    private string FeatureServerQuery(int layerIndex, string query)
        => $"/rest/services/{_serviceName}/FeatureServer/{layerIndex}/query?f=json&{query}";

    private Task CreateSquareTableAsync(string table, int srid)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync(string.Create(CultureInfo.InvariantCulture, $"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(MultiPolygon, {srid}) NOT NULL);
            INSERT INTO public.{table} VALUES (1, 'square', ST_Transform(ST_GeomFromText(
                'MULTIPOLYGON((({SquareWest} {SquareSouth},{SquareEast} {SquareSouth},{SquareEast} {SquareNorth},{SquareWest} {SquareNorth},{SquareWest} {SquareSouth})))',
                4326), {srid}));
            """));

    private PublishLayerRequest SquareLayerRequest(string table, int srid) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = $"Square {srid}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "MultiPolygon",
        Srid = srid,
        PrimaryKey = "id",
        Fields = _idNameFields,
        Enabled = true
    };
}
