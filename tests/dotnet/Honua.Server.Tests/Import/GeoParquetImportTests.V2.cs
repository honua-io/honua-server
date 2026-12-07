// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed partial class GeoParquetImportTests
{
    [IntegrationTheory]
    [InlineData("with-geo", "EPSG:3857", 3857)]
    [InlineData("native-only", "EPSG:3857", 3857)]
    [InlineData("native-only", "srid:3857", 3857)]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_WithGeoParquet2NativeGeometry_ImportsWithParquetCrs(
        string metadataMode,
        string parquetCrs,
        int expectedSrid)
    {
        var includeGeoMetadata = metadataMode == "with-geo";
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IncludeGeoMetadata = includeGeoMetadata,
            ParquetCrs = parquetCrs,
            X = -14000d,
            Y = 6711000d
        });
        using var content = CreateUploadContent(
            stream.ToArray(),
            $"v2_{expectedSrid}.parquet",
            $"geoparquet_v2_{metadataMode.Replace('-', '_')}_{parquetCrs.Replace(':', '_')}",
            targetSrid: expectedSrid);

        using var response = await _client.PostAsync("/api/v1/admin/import/upload", content);
        var responseJson = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseJson);
        using var document = JsonDocument.Parse(responseJson);
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(responseJson);

        var schema = document.RootElement.GetProperty("schema").GetString()!;
        var table = document.RootElement.GetProperty("physicalTableName").GetString()!;
        using var identifiers = new Npgsql.NpgsqlCommandBuilder();
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT ST_SRID(geometry), ST_X(geometry), ST_Y(geometry) FROM {identifiers.QuoteIdentifier(schema)}.{identifiers.QuoteIdentifier(table)}";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue(responseJson);
        reader.GetInt32(0).Should().Be(expectedSrid);
        reader.GetDouble(1).Should().BeApproximately(-14000d, 1e-6);
        reader.GetDouble(2).Should().BeApproximately(6711000d, 1e-6);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_WithGeoParquet2Geography_RefusesBeforeDatabaseWrite()
    {
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IsGeography = true,
            GeographyAlgorithm = 4,
            IncludeGeoMetadata = false
        });
        using var content = CreateUploadContent(stream.ToArray(), "v2_geog.parquet", "geoparquet_v2_geog");

        using var response = await _client.PostAsync("/api/v1/admin/import/upload", content);
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("karney").And.Contain("planar");
    }
}
