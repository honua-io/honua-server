// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Tests.ParquetUnitSupport;
using Npgsql;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const short GeographyExportGeospatialStatisticsField = 17;
    private const short GeographyExportBoundingBoxField = 1;
    private const short GeographyExportGeometryTypesField = 2;
    private const int GeographyExportOgcPointType = 1;

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Operation(Operations.Export)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task PublishLayer_PostGisGeographyColumn_RecordsGeographyAndExportsGeoParquetGeography()
    {
        var geographyTable = $"geog_{Guid.NewGuid():N}";
        await CreateGeographyTableAsync(geographyTable);
        try
        {
            var layer = await PublishLayerAsync(new PublishLayerRequest
            {
                Schema = _schema,
                Table = geographyTable,
                LayerName = "Geodesic cities",
                ServiceName = _serviceName,
                PrimaryKey = "id",
                Fields = ["id", "name"],
                Enabled = true
            });
            TrackPublishedLayer(layer);

            await AssertPublishedGeographyMetadataAsync(layer.StorageLayerId);

            var exportBytes = await GetSuccessfulBytesAsync(
                $"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=geoparquet");
            AssertExportedSphericalGeography(exportBytes);

            var queryBytes = await GetSuccessfulBytesAsync(
                $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&f=parquet");
            ReadGeoColumnMetadata(queryBytes).GetProperty("edges").GetString().Should().Be("spherical");

            var projectedBytes = await GetSuccessfulBytesAsync(
                $"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}/query?where=1%3D1&outFields=*&outSR=3857&f=parquet");
            ReadGeoColumnMetadata(projectedBytes).TryGetProperty("edges", out _)
                .Should().BeFalse("projected output coordinates have planar edges");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{geographyTable};");
        }
    }

    [IntegrationTheory]
    [InlineData(4674, -47.8825, -15.7942)]
    [InlineData(4267, -105.0, 40.0)]
    [Operation(Operations.Create)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.Wfs20)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [Endpoint("GET /wfs")]
    public async Task PublishLayer_NonWgs84GeographicSrid_RecordsGeographicAndFiltersDWithinInMeters(
        int srid, double lon, double lat)
    {
        var table = $"geog_srid_{srid}_{Guid.NewGuid():N}";
        var layerName = $"GeoLayer_{srid}_{Guid.NewGuid():N}";
        await SeedGeographicSridPointsAsync(table, srid, (lon, lat));
        try
        {
            var layer = await PublishLayerAsync(new PublishLayerRequest
            {
                Schema = _schema,
                Table = table,
                LayerName = layerName,
                ServiceName = _serviceName,
                PrimaryKey = "id",
                GeometryColumn = "geom",
                GeometryType = "Point",
                Srid = srid,
                Fields = ["id", "name"],
                Enabled = true
            });
            TrackPublishedLayer(layer);

            var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
            var binding = graph.StorageBindings.Single(candidate => candidate.StorageLayerId == layer.StorageLayerId);
            var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == binding.ResourceId);
            resource.Spatial!.SpatialReference!.IsGeographic.Should().BeTrue();
            resource.Spatial.StorageCrs!.IsGeographic.Should().BeTrue();

            await AssertWfsDWithinMetersMatchesNearAsync(layerName, lon, lat);
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private Task SeedGeographicSridPointsAsync(string table, int srid, (double Lon, double Lat) origin)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            CREATE TABLE public.{table} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geom geometry(Point, {srid}) NOT NULL
            );
            INSERT INTO public.{table} (id, name, geom)
            VALUES
                (1, 'Near', ST_SetSRID(ST_MakePoint({origin.Lon}, {origin.Lat}), {srid})),
                (2, 'Far', ST_SetSRID(ST_MakePoint({origin.Lon + 1.0}, {origin.Lat}), {srid}));
            """));

    private async Task AssertWfsDWithinMetersMatchesNearAsync(string layerName, double lon, double lat)
    {
        var filterXml = string.Create(
            CultureInfo.InvariantCulture,
            $"<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\"><fes:DWithin><fes:ValueReference>geom</fes:ValueReference><gml:Point srsName=\"urn:ogc:def:crs:OGC::CRS84\"><gml:pos>{lon} {lat}</gml:pos></gml:Point><fes:Distance uom=\"m\">1000</fes:Distance></fes:DWithin></fes:Filter>");
        var wfsUrl = $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={_serviceName}:{layerName}&OUTPUTFORMAT=application/json&FILTER={Uri.EscapeDataString(filterXml)}";
        using var response = await _client.GetAsync(wfsUrl);
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);

        using var document = JsonDocument.Parse(payload);
        var names = document.RootElement.GetProperty("features").EnumerateArray()
            .Select(static feature => feature.GetProperty("properties").GetProperty("name").GetString()!)
            .ToArray();
        names.Should().Equal(["Near"]);
    }

    private Task CreateGeographyTableAsync(string tableName)
        => _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{tableName} (
                id integer PRIMARY KEY,
                name text NOT NULL,
                geog geography(Point, 4326) NOT NULL
            );
            INSERT INTO public.{tableName} (id, name, geog)
            VALUES
                (1, 'Honolulu', ST_GeogFromText('SRID=4326;POINT(-157.8583 21.3069)')),
                (2, 'Reykjavik', ST_GeogFromText('SRID=4326;POINT(-21.9426 64.1466)'));
            """);

    private async Task AssertPublishedGeographyMetadataAsync(int storageLayerId)
    {
        await using (var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT field_type FROM honua.layer_fields WHERE layer_id = @layerId AND field_name = 'geog';",
            connection))
        {
            command.Parameters.AddWithValue("@layerId", storageLayerId);
            (await command.ExecuteScalarAsync()).Should().Be("Geography");
        }

        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var binding = graph.StorageBindings.Single(candidate => candidate.StorageLayerId == storageLayerId);
        var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == binding.ResourceId);
        resource.HasGeodesicGeometry().Should().BeTrue();
        var geogField = resource.FindPrimaryGeometryField();
        geogField.Should().NotBeNull();
        geogField!.Name.Should().Be("geog");
        geogField.Type.Should().Be(MetadataV2FieldType.Geography);
        geogField.Editable.Should().BeFalse();
        resource.Display?.DisplayField.Should().Be("name");
    }

    private async Task<byte[]> GetSuccessfulBytesAsync(string url)
    {
        using var response = await _client.GetAsync(url);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        return bytes;
    }

    private static JsonElement ReadGeoColumnMetadata(byte[] parquetBytes)
    {
        using var stream = new MemoryStream(parquetBytes, writable: false);
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        return geo.RootElement.GetProperty("columns").GetProperty("geometry").Clone();
    }

    private static void AssertExportedSphericalGeography(byte[] parquetBytes)
    {
        using var stream = new MemoryStream(parquetBytes, writable: false);
        var column = ParquetGeospatialSchemaReader.Read(stream).Should().ContainSingle().Subject;
        column.Kind.Should().Be(ParquetGeospatialKind.Geography);
        column.EdgeAlgorithm.Should().Be("spherical");
        column.Crs.Should().BeNull("an omitted Parquet crs is the OGC:CRS84 default");

        stream.Position = 0;
        var (footer, _) = ParquetFooter.Read(stream);
        foreach (var rowGroup in ParquetFooter.RowGroups(footer))
        {
            var statistics = ParquetFooter.ColumnMetadata(rowGroup, "geometry").StructField(GeographyExportGeospatialStatisticsField);
            statistics.Has(GeographyExportBoundingBoxField).Should().BeFalse();
            statistics.ListField(GeographyExportGeometryTypesField).Should().Equal(GeographyExportOgcPointType);
        }

        stream.Position = 0;
        using var reader = ArrowParquetTestReader.OpenLeavingStreamOpen(stream);
        using var geo = JsonDocument.Parse(reader.Schema.Metadata["geo"]);
        geo.RootElement.GetProperty("columns").GetProperty("geometry").GetProperty("edges").GetString().Should().Be("spherical");
        using var extension = JsonDocument.Parse(reader.Schema.GetFieldByName("geometry").Metadata!["ARROW:extension:metadata"]);
        extension.RootElement.GetProperty("edges").GetString().Should().Be("spherical");
    }
}
