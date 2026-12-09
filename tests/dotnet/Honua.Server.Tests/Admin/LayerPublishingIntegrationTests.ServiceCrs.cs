// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const int NewYorkStatePlaneSrid = 2263;
    private const int WebMercatorSrid = 3857;
    private const int AlaskaAlbersSrid = 3338;
    private const double ManhattanWest = -74.02;
    private const double ManhattanSouth = 40.70;
    private const double ManhattanEast = -73.98;
    private const double ManhattanNorth = 40.74;
    private const double StatePlaneFeetTolerance = 1.0;
    private const string Crs84ContentCrs = "<http://www.opengis.net/def/crs/OGC/1.3/CRS84>";

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task PublishWgs84LayerIntoStatePlaneService_ServesTheReprojectedCopyConsistently()
    {
        var statePlaneTable = $"crs_state_plane_{Guid.NewGuid():N}";
        var wgs84Table = $"crs_wgs84_{Guid.NewGuid():N}";
        try
        {
            await UseServerFeatureStoreConnectionAsync();
            await CreateManhattanTableAsync(statePlaneTable, NewYorkStatePlaneSrid);
            await CreateManhattanTableAsync(wgs84Table, 4326);
            TrackPublishedLayer(await PublishLayerAsync(ManhattanLayerRequest(statePlaneTable, NewYorkStatePlaneSrid, "source")));

            var layer = await PublishLayerAsync(ManhattanLayerRequest(wgs84Table, 4326, "managed"));

            layer.Srid.Should().Be(NewYorkStatePlaneSrid);
            await AssertFeatureServerServesStatePlaneAsync(layer.ServiceLayerIndex!.Value, await ManhattanInStatePlaneAsync());
            await AssertOgcCollectionStoresStatePlaneAsync(layer.StorageLayerId);
            await AssertManhattanTileIsServedAsync(layer.StorageLayerId);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"DROP TABLE IF EXISTS public.{statePlaneTable}; DROP TABLE IF EXISTS public.{wgs84Table};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishHawaiiLayerIntoStatePlaneService_IsRefusedAsOutsideTheCrsAreaOfUse()
    {
        var statePlaneTable = $"crs_state_plane_{Guid.NewGuid():N}";
        var hawaiiTable = $"crs_hawaii_{Guid.NewGuid():N}";
        try
        {
            await UseServerFeatureStoreConnectionAsync();
            await CreateManhattanTableAsync(statePlaneTable, NewYorkStatePlaneSrid);
            await CreateSquareTableAsync(hawaiiTable, 4326);
            TrackPublishedLayer(await PublishLayerAsync(ManhattanLayerRequest(statePlaneTable, NewYorkStatePlaneSrid, "source")));

            using var request = JsonContent.Create(ManhattanLayerRequest(hawaiiTable, 4326, "managed"), options: _jsonOptions);
            using var response = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers", request);

            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, payload);
            payload.Should().Contain($"outside the area EPSG:{NewYorkStatePlaneSrid} is defined for");
            using var layers = await GetJsonAsync($"/rest/services/{_serviceName}/FeatureServer?f=json");
            layers.RootElement.GetProperty("layers").GetArrayLength().Should().Be(1);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"DROP TABLE IF EXISTS public.{statePlaneTable}; DROP TABLE IF EXISTS public.{hawaiiTable};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishIntoAlaskaService_AcceptsDataAcrossTheAntimeridianAndRefusesDataBeyondIt()
    {
        var alaskaTable = $"crs_alaska_{Guid.NewGuid():N}";
        var aleutianTable = $"crs_aleutian_{Guid.NewGuid():N}";
        var straddlingTable = $"crs_straddling_{Guid.NewGuid():N}";
        try
        {
            await UseServerFeatureStoreConnectionAsync();
            await CreateSquaresTableAsync(alaskaTable, AlaskaAlbersSrid, (-150.0, 61.0));
            await CreateSquaresTableAsync(aleutianTable, 4326, (175.0, 52.0), (-175.0, 52.0));
            await CreateSquaresTableAsync(straddlingTable, 4326, (175.0, 52.0), (-175.0, 52.0), (0.0, 60.0));
            TrackPublishedLayer(await PublishLayerAsync(ManhattanLayerRequest(alaskaTable, AlaskaAlbersSrid, "source")));

            var aleutians = await PublishLayerAsync(ManhattanLayerRequest(aleutianTable, 4326, "managed"));
            aleutians.Srid.Should().Be(AlaskaAlbersSrid);

            using var request = JsonContent.Create(ManhattanLayerRequest(straddlingTable, 4326, "managed"), options: _jsonOptions);
            using var response = await _client.PostAsync($"/api/v1/admin/connections/{_connectionId}/layers", request);
            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, payload);
            payload.Should().Contain($"outside the area EPSG:{AlaskaAlbersSrid} is defined for");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"DROP TABLE IF EXISTS public.{alaskaTable}; DROP TABLE IF EXISTS public.{aleutianTable}; DROP TABLE IF EXISTS public.{straddlingTable};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoParquetOfStatePlaneLayer_BothPathsWriteWgs84AndStateIt()
    {
        var statePlaneTable = $"crs_state_plane_{Guid.NewGuid():N}";
        try
        {
            await CreateManhattanTableAsync(statePlaneTable, NewYorkStatePlaneSrid);
            TrackPublishedLayer(await PublishLayerAsync(ManhattanLayerRequest(statePlaneTable, NewYorkStatePlaneSrid, "source")));

            await AssertWgs84GeoParquetAsync($"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=geoparquet");
            await AssertWgs84GeoParquetAsync(
                $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&f=parquet");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{statePlaneTable};");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task GeoParquetOfWebMercatorLayer_BothPathsWriteTheLayerCrsAndStateIt()
    {
        var mercatorTable = $"crs_mercator_{Guid.NewGuid():N}";
        try
        {
            await CreateManhattanTableAsync(mercatorTable, WebMercatorSrid);
            TrackPublishedLayer(await PublishLayerAsync(ManhattanLayerRequest(mercatorTable, WebMercatorSrid, "source")));

            await AssertGeoParquetCrsAsync(
                $"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=geoparquet", WebMercatorSrid);
            await AssertGeoParquetCrsAsync(
                $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&f=parquet", WebMercatorSrid);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{mercatorTable};");
        }
    }

    private async Task AssertFeatureServerServesStatePlaneAsync(int layerIndex, Envelope expected)
    {
        using (var metadata = await GetJsonAsync($"/rest/services/{_serviceName}/FeatureServer/{layerIndex}?f=json"))
        {
            metadata.RootElement.GetProperty("extent").GetProperty("spatialReference").GetProperty("wkid").GetInt32()
                .Should().Be(NewYorkStatePlaneSrid);
            AssertStatePlaneExtent(metadata.RootElement.GetProperty("extent"), expected);
        }

        using var query = await GetJsonAsync(FeatureServerQuery(layerIndex, "where=1%3D1&outFields=id"));
        query.RootElement.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(NewYorkStatePlaneSrid);
        var ring = query.RootElement.GetProperty("features")[0].GetProperty("geometry").GetProperty("rings")[0];
        ring.EnumerateArray().Select(vertex => vertex[0].GetDouble()).Min()
            .Should().BeApproximately(expected.MinX, StatePlaneFeetTolerance);
        ring.EnumerateArray().Select(vertex => vertex[1].GetDouble()).Max()
            .Should().BeApproximately(expected.MaxY, StatePlaneFeetTolerance);
    }

    private async Task AssertOgcCollectionStoresStatePlaneAsync(int storageLayerId)
    {
        using var collection = await GetJsonAsync($"/ogc/features/collections/{storageLayerId}?f=json");
        collection.RootElement.GetProperty("storageCrs").GetString()
            .Should().Be($"http://www.opengis.net/def/crs/EPSG/0/{NewYorkStatePlaneSrid}");
        var bbox = collection.RootElement.GetProperty("extent").GetProperty("spatial").GetProperty("bbox")[0];
        bbox[0].GetDouble().Should().BeApproximately(ManhattanWest, 0.01);
        bbox[1].GetDouble().Should().BeApproximately(ManhattanSouth, 0.01);
        bbox[2].GetDouble().Should().BeApproximately(ManhattanEast, 0.01);
        bbox[3].GetDouble().Should().BeApproximately(ManhattanNorth, 0.01);
    }

    private async Task AssertManhattanTileIsServedAsync(int storageLayerId)
    {
        var (tileX, tileY) = WebMercatorTile((ManhattanWest + ManhattanEast) / 2, (ManhattanSouth + ManhattanNorth) / 2, 12);
        using var tile = await _client.GetAsync($"/tiles/{storageLayerId}/12/{tileX}/{tileY}.mvt");
        tile.StatusCode.Should().Be(HttpStatusCode.OK);
        (await tile.Content.ReadAsByteArrayAsync()).Should().NotBeEmpty();
    }

    private async Task AssertWgs84GeoParquetAsync(string path)
    {
        var envelope = await AssertGeoParquetCrsAsync(path, 4326);
        envelope.MinX.Should().BeApproximately(ManhattanWest, 0.0001, path);
        envelope.MaxY.Should().BeApproximately(ManhattanNorth, 0.0001, path);
    }

    // Returns the first geometry's envelope as written.
    private async Task<Envelope> AssertGeoParquetCrsAsync(string path, int expectedSrid)
    {
        using var response = await _client.GetAsync(path);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        var expectedContentCrs = expectedSrid == 4326
            ? Crs84ContentCrs
            : $"<http://www.opengis.net/def/crs/EPSG/0/{expectedSrid}>";
        response.Headers.GetValues("Content-Crs").Should().ContainSingle().Which.Should().Be(expectedContentCrs, path);

        await using var exported = new MemoryStream(bytes);
        await using var stream = ParquetNetCompatibleFooter.WithoutGeospatialAnnotations(exported);
        using var parquet = await Parquet.ParquetReader.CreateAsync(stream);
        using var geo = JsonDocument.Parse(parquet.CustomMetadata["geo"]);
        var primaryColumn = geo.RootElement.GetProperty("primary_column").GetString()!;
        var hasCrs = geo.RootElement.GetProperty("columns").GetProperty(primaryColumn).TryGetProperty("crs", out var crs);
        if (expectedSrid == 4326)
        {
            hasCrs.Should().BeFalse("GeoParquet without a crs field is OGC:CRS84");
        }
        else
        {
            crs.GetProperty("id").GetProperty("code").GetInt32().Should().Be(expectedSrid, path);
        }

        var geometryField = parquet.Schema.GetDataFields().Single(field => field.Name == primaryColumn);
        using var rowGroup = parquet.OpenRowGroupReader(0);
        var column = await rowGroup.ReadColumnAsync(geometryField);
        return new WKBReader().Read((byte[])column.Data.GetValue(0)!).EnvelopeInternal;
    }

    private async Task<Envelope> ManhattanInStatePlaneAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = string.Create(CultureInfo.InvariantCulture, $"""
            SELECT ST_XMin(box), ST_YMin(box), ST_XMax(box), ST_YMax(box)
            FROM (SELECT ST_Transform(ST_MakeEnvelope({ManhattanWest}, {ManhattanSouth}, {ManhattanEast}, {ManhattanNorth}, 4326),
                {NewYorkStatePlaneSrid})::box2d AS box) projected;
            """);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new Envelope(reader.GetDouble(0), reader.GetDouble(2), reader.GetDouble(1), reader.GetDouble(3));
    }

    // The service reports the transformed outline of the stored square, which contains the square.
    private static void AssertStatePlaneExtent(JsonElement extent, Envelope expected)
    {
        var slack = expected.Width * 0.02;
        extent.GetProperty("xmin").GetDouble().Should().BeInRange(expected.MinX - slack, expected.MinX + StatePlaneFeetTolerance);
        extent.GetProperty("ymin").GetDouble().Should().BeInRange(expected.MinY - slack, expected.MinY + StatePlaneFeetTolerance);
        extent.GetProperty("xmax").GetDouble().Should().BeInRange(expected.MaxX - StatePlaneFeetTolerance, expected.MaxX + slack);
        extent.GetProperty("ymax").GetDouble().Should().BeInRange(expected.MaxY - StatePlaneFeetTolerance, expected.MaxY + slack);
    }

    private static (int X, int Y) WebMercatorTile(double longitude, double latitude, int zoom)
    {
        var tiles = 1 << zoom;
        var latitudeRadians = latitude * Math.PI / 180.0;
        var x = (int)Math.Floor((longitude + 180.0) / 360.0 * tiles);
        var y = (int)Math.Floor((1.0 - (Math.Log(Math.Tan(latitudeRadians) + (1.0 / Math.Cos(latitudeRadians))) / Math.PI)) / 2.0 * tiles);
        return (x, y);
    }

    private Task CreateManhattanTableAsync(string table, int srid)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync(string.Create(CultureInfo.InvariantCulture, $"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(MultiPolygon, {srid}) NOT NULL);
            INSERT INTO public.{table} VALUES (1, 'manhattan', ST_Transform(ST_Multi(
                ST_MakeEnvelope({ManhattanWest}, {ManhattanSouth}, {ManhattanEast}, {ManhattanNorth}, 4326)), {srid}));
            """));

    // One 0.2-degree square per center, stored in the given SRID.
    private Task CreateSquaresTableAsync(string table, int srid, params (double Lon, double Lat)[] centers)
    {
        var rows = string.Join(", ", centers.Select((center, index) => string.Create(CultureInfo.InvariantCulture,
            $"({index + 1}, 'square {index + 1}', ST_Transform(ST_Multi(ST_MakeEnvelope({center.Lon - 0.1}, {center.Lat - 0.1}, {center.Lon + 0.1}, {center.Lat + 0.1}, 4326)), {srid}))")));
        return _fixture.Postgres.ExecuteDdlUnderLockAsync(string.Create(CultureInfo.InvariantCulture, $"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(MultiPolygon, {srid}) NOT NULL);
            INSERT INTO public.{table} VALUES {rows};
            """));
    }

    private PublishLayerRequest ManhattanLayerRequest(string table, int srid, string storageMode) => new()
    {
        Schema = "public",
        Table = table,
        LayerName = $"Layer {srid} {table}",
        ServiceName = _serviceName,
        GeometryColumn = "geom",
        GeometryType = "MultiPolygon",
        Srid = srid,
        PrimaryKey = "id",
        Fields = _idNameFields,
        StorageMode = storageMode,
        Enabled = true
    };
}
