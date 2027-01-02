// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.IO;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Coverages;

public sealed partial class OgcCoveragesEndpointsTests
{
    [IntegrationTheory]
    [InlineData("Lon(-122.48:-122.38)", "Lon")]
    [InlineData("Lat(37.72:37.80)", "Lat")]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_SingleAxisGeographicSubset_ProjectedUtmRasterPreservesFullOmittedAxis(
        string subset,
        string constrainedAxis)
    {
        var utmRaster = CreateUtmRasterInfo();
        _rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(utmRaster));

        using var response = await _fixture.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?subset={Uri.EscapeDataString(subset)}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var clip = _exportQueries.Single().ClipRegion!.Value;
        clip.Srid.Should().Be(4326);
        clip.WholeCells.Should().BeTrue();
        var (width, height, count) = await ClipProjectedRasterInPostgisAsync(utmRaster, clip);
        if (constrainedAxis == "Lon")
        {
            height.Should().Be(64);
            width.Should().BeInRange(20, 40);
        }
        else
        {
            width.Should().Be(64);
            height.Should().BeInRange(20, 40);
        }
        count.Should().Be((long)width * height);
    }

    [IntegrationTheory]
    [InlineData("Lon(-130:-115)")]
    [InlineData("Lon(-180:180)")]
    [InlineData("Lat(-90:90)")]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_SingleAxisGeographicSubset_ProjectedUtmRasterPreservesFullOmittedAxis_WhenTrimIsWiderThanTheRaster(string subset)
    {
        var utmRaster = CreateUtmRasterInfo();
        _rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(utmRaster));

        using var response = await _fixture.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?subset={Uri.EscapeDataString(subset)}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var clip = _exportQueries.Single().ClipRegion!.Value;
        (await ClipProjectedRasterInPostgisAsync(utmRaster, clip)).Should().Be((64, 64, 64L * 64));
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_LonOnlySubset_WebMercatorRasterTransformsWithoutPoleOverflow()
    {
        var mercatorRaster = CreateRasterInfo() with
        {
            Srid = 3857,
            GeoTransform = [-13636637, 347.875, 0, 4565378, 0, -441.125],
            Extent = new RasterExtent
            {
                XMin = -13636637,
                YMin = 4537146,
                XMax = -13614373,
                YMax = 4565378,
                Srid = 3857
            }
        };
        _rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(mercatorRaster));

        using var response = await _fixture.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?subset={Uri.EscapeDataString("Lon(-122.48:-122.38)")}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var clip = _exportQueries.Single().ClipRegion!.Value;
        var (width, height, count) = await ClipProjectedRasterInPostgisAsync(mercatorRaster, clip);
        height.Should().Be(64);
        width.Should().BeInRange(20, 40);
        count.Should().Be((long)width * height);
    }

    // The store exports a window across the antimeridian at the width of the whole globe.
    [IntegrationTheory]
    [InlineData("subset=Lon(170:-170),Lat(0:10)&resolution=0.04")]
    [InlineData("subset=Lon(170:-170),Lat(0:10)&scale-factor=1")]
    [InlineData("subset=Lon(170:-170),Lat(0:10)")]
    [InlineData("bbox=170,0,-170,10&resolution=0.04")]
    [InlineData("bbox=170,0,-170,10")]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_GetCoverage_AntimeridianWindowExportedOverTheSizeLimit_IsRefusedBeforeExport(string window)
    {
        UseGlobalRasterWiderThanTheSizeLimit();

        using var response = await _fixture.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?{window}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("8192");
        _exportQueries.Should().BeEmpty();
    }

    [IntegrationTheory]
    [InlineData("subset=Lon(170:-170),Lat(0:10)&resolution=0.05", 2)]
    [InlineData("bbox=170,0,-170,10&resolution=0.05", 2)]
    [InlineData("subset=Lon(160:180),Lat(0:10)&resolution=0.04", 1)]
    [InlineData("subset=Lon(160:180),Lat(0:10)", 1)]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_GetCoverage_WindowExportedWithinTheSizeLimit_IsExported(string window, int clipParts)
    {
        UseGlobalRasterWiderThanTheSizeLimit();

        using var response = await _fixture.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?{window}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var clip = _exportQueries.Should().ContainSingle().Subject.ClipRegion;
        new WKBReader().Read(clip!.Value.Geometry).NumGeometries.Should().Be(clipParts);
    }

    [IntegrationTheory]
    [InlineData("subset=Lon(170:-170),Lat(0:10)&resolution=0.04")]
    [InlineData("bbox=170,0,-170,10&resolution=0.04")]
    [Operation(Operations.Export)]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_GetCoverage_AntimeridianWindowOnARegionalRaster_IsSizedByTheRaster(string window)
    {
        UseRasterFromLongitude(160);

        using var response = await _fixture.Client.GetAsync(
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage?{window}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        _exportQueries.Should().ContainSingle();
    }

    private void UseGlobalRasterWiderThanTheSizeLimit() => UseRasterFromLongitude(-180);

    private void UseRasterFromLongitude(int west)
    {
        const int cellsPerDegree = 25;
        var raster = CreateRasterInfo() with
        {
            Width = (180 - west) * cellsPerDegree,
            Height = 4500,
            GeoTransform = [west, 0.04, 0, 90.0, 0, -0.04],
            Extent = new RasterExtent
            {
                XMin = west,
                YMin = -90.0,
                XMax = 180.0,
                YMax = 90.0,
                Srid = 4326
            }
        };
        _rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<RasterInfo?>(raster));
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/coverages/openapi.json")]
    public async Task Coverages_OpenApiSpec_AdvertisesZarrCoverageJsonDatetimeAndCollectionMetadata()
    {
        using var response = await _fixture.Client.GetAsync("/ogc/coverages/openapi.json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var document = JsonDocument.Parse(body);
        var coverageGet = document.RootElement.GetProperty("paths").GetProperty("/collections/{collectionId}/coverage").GetProperty("get");
        var parameters = coverageGet.GetProperty("parameters").EnumerateArray().ToArray();
        parameters.Select(ParameterName).Should().Contain("datetime");

        var formatValues = parameters
            .Single(param => ParameterName(param) == "f")
            .GetProperty("schema").GetProperty("enum").EnumerateArray().Select(item => item.GetString()).ToArray();
        formatValues.Should().Contain(["covjson", "coveragejson", "json", "application/prs.coverage+json"]);

        var subsetDescription = parameters
            .Single(param => ParameterName(param) == "subset")
            .GetProperty("description").GetString();
        subsetDescription.Should().NotContain("dimension-index subset contract").And.Contain("coordinate");
        coverageGet.GetProperty("responses").GetProperty("200").GetProperty("content")
            .TryGetProperty("application/prs.coverage+json", out _).Should().BeTrue();

        var collectionProperties = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("CoverageCollection").GetProperty("properties");
        collectionProperties.TryGetProperty("domainset", out _).Should().BeTrue();
        collectionProperties.TryGetProperty("rangetype", out _).Should().BeTrue();
        collectionProperties.TryGetProperty("geozarr", out _).Should().BeTrue();
    }

    private static string? ParameterName(JsonElement parameter)
        => parameter.TryGetProperty("name", out var name) ? name.GetString() : null;

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/coverages/collections")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/schema")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    public async Task Coverages_TransientDatabaseOutage_ReturnsServiceUnavailableWithRetryAfter()
    {
        var outage = new PostgresException(
            "terminating connection due to administrator command",
            "FATAL",
            "FATAL",
            "57P01");
        _rasterStore.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<RasterInfo?>(outage));

        var paths = new[]
        {
            "/ogc/coverages/collections",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/schema",
            $"/ogc/coverages/collections/{WebAppFixture.TestLayerId}/coverage"
        };

        foreach (var path in paths)
        {
            using var response = await _fixture.Client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "path {0} returned: {1}", path, body);
            response.Headers.TryGetValues("Retry-After", out var retryAfter).Should().BeTrue("path {0} should set Retry-After", path);
            retryAfter!.Single().Should().MatchRegex("^[1-9][0-9]*$");
            body.Should().NotContain("terminating connection");
        }
    }

    private async Task<(int Width, int Height, long Count)> ClipProjectedRasterInPostgisAsync(
        RasterInfo raster,
        RasterClipRegion clip)
    {
        var transform = raster.GeoTransform!;
        await using var connection = await _fixture.Postgres.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        var trimmedRaster = RasterWholeCellTrimSql.Trim(
            "ST_AddBand(ST_MakeEmptyRaster(@width, @height, @ulx, @uly, @sx, @sy, 0, 0, @srid), '32BF'::text, 7, -9999)",
            RasterWholeCellTrimSql.ReprojectedRegion("ST_GeomFromWKB(@clip, @clipSrid)", "@srid"));
        command.CommandText = $"""
            WITH clipped AS (SELECT {trimmedRaster} AS rast)
            SELECT ST_Width(rast), ST_Height(rast), ST_Count(rast) FROM clipped
            """;
        command.Parameters.AddWithValue("width", raster.Width);
        command.Parameters.AddWithValue("height", raster.Height);
        command.Parameters.AddWithValue("ulx", transform[0]);
        command.Parameters.AddWithValue("uly", transform[3]);
        command.Parameters.AddWithValue("sx", transform[1]);
        command.Parameters.AddWithValue("sy", transform[5]);
        command.Parameters.AddWithValue("srid", raster.Srid!.Value);
        command.Parameters.AddWithValue("clip", clip.Geometry);
        command.Parameters.AddWithValue("clipSrid", clip.Srid!.Value);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.IsDBNull(0).Should().BeFalse("projected subset clip must intersect the raster");
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2));
    }

    private static RasterInfo CreateUtmRasterInfo()
        => CreateRasterInfo() with
        {
            Srid = 32610,
            GeoTransform = [540000, 312.5, 0, 4190000, 0, -312.5],
            Extent = new RasterExtent
            {
                XMin = 540000,
                YMin = 4170000,
                XMax = 560000,
                YMax = 4190000,
                Srid = 32610
            }
        };
}
