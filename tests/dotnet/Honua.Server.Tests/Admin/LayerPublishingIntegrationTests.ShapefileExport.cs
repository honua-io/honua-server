// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const int ShapeTypeOffset = 32;
    private const int PointZShapeType = 11;

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    public async Task Export_ShapefileOfAttributeOnlyLayer_WritesTheTableAsDbf()
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} DROP COLUMN geom;");
        await PublishDirtyLayerAsync(new(_idNamePopulationFields) { GeometryColumn = null });

        var (status, bytes) = await ExportShapefileAsync();

        status.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var names = archive.Entries.Select(entry => entry.Name).ToList();
        names.Should().Contain("export.dbf");
        names.Should().NotContain("export.shp");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    public async Task Export_ShapefileWhereLaterRowsCarryZ_WritesEveryRowAsPointZ()
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName} ALTER COLUMN geom TYPE geometry USING geom;
            INSERT INTO public.{_tableName} (name, population, geom) VALUES
              ('Raised', 200, ST_GeomFromText('POINT Z (2 2 5)', 4326));
            """);
        await PublishDirtyLayerAsync(new(_idNamePopulationFields));

        var (status, bytes) = await ExportShapefileAsync();

        status.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        using var shp = new MemoryStream();
        await archive.GetEntry("export.shp")!.Open().CopyToAsync(shp);
        BinaryPrimitives.ReadInt32LittleEndian(shp.ToArray().AsSpan(ShapeTypeOffset)).Should().Be(PointZShapeType);
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    public async Task Export_ShapefileWithNumberWiderThanDbf_RefusesNamingTheField()
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} ADD COLUMN amount numeric; UPDATE public.{_tableName} SET amount = 1e25;");
        await PublishDirtyLayerAsync(new(["id", "name", "population", "amount"]));

        var (status, bytes) = await ExportShapefileAsync();
        var payload = Encoding.UTF8.GetString(bytes);

        AssertControlledRefusal(status, payload);
        payload.Should().Contain("amount").And.NotContain("1E+25");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    public async Task Export_ShapefileWithMoreThan255Columns_RefusesNamingTheDbfLimit()
    {
        await UseServerFeatureStoreConnectionAsync();
        var columns = Enumerable.Range(1, 300).Select(index => $"c{index}").ToArray();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync(
            $"ALTER TABLE public.{_tableName} {string.Join(", ", columns.Select(column => $"ADD COLUMN {column} integer"))};");
        await PublishDirtyLayerAsync(new([.. _idNamePopulationFields, .. columns]));

        var (status, bytes) = await ExportShapefileAsync();
        var payload = Encoding.UTF8.GetString(bytes);

        AssertControlledRefusal(status, payload);
        payload.Should().Contain("255");
    }

    // The refusal is written by the server, never the DBF library's own exception text.
    private static void AssertControlledRefusal(HttpStatusCode status, string payload)
    {
        status.Should().Be(HttpStatusCode.BadRequest, payload);
        payload.Should().Contain("Shapefile export cannot write this layer")
            .And.NotContain("dBASE")
            .And.NotContain("field value");
    }

    private async Task<(HttpStatusCode Status, byte[] Bytes)> ExportShapefileAsync()
    {
        using var response = await _client.GetAsync(
            $"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=shapefile");
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
    }
}
