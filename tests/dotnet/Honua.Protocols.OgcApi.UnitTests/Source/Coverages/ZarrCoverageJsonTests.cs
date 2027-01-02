// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Protocols.Ogc.Api.Coverages.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Coverages;

[Protocol(TestProtocols.OgcApiCoverages)]
[Operation(Operations.Export)]
public sealed class ZarrCoverageJsonTests
{
    private const string Root = "coverage-json";
    private const int GridSize = 10;

    [UnitTheory]
    [InlineData(4326, new[] { "GeographicCRS", "http://www.opengis.net/def/crs/OGC/1.3/CRS84" }, new[] { "x", "y" })]
    [InlineData(4269, new[] { "GeographicCRS", "http://www.opengis.net/def/crs/EPSG/0/4269" }, new[] { "y", "x" })]
    [InlineData(3006, new[] { "ProjectedCRS", "http://www.opengis.net/def/crs/EPSG/0/3006" }, new[] { "y", "x" })]
    [InlineData(3857, new[] { "ProjectedCRS", "http://www.opengis.net/def/crs/EPSG/0/3857" }, new[] { "x", "y" })]
    public async Task GetCoverageAsync_GeoreferencedStore_WritesGridAxesInTheOrderOfTheirCrs(
        int srid, string[] crsTypeAndId, string[] coordinates)
    {
        using var coverage = await ReadCoverageJsonAsync(await CreateRegistrationAsync(srid));

        var domain = coverage.RootElement.GetProperty("domain");
        domain.GetProperty("domainType").GetString().Should().Be("Grid");
        domain.GetProperty("axes").EnumerateObject().Select(axis => axis.Name).Should().BeEquivalentTo("x", "y");
        var referencing = domain.GetProperty("referencing")[0];
        Strings(referencing.GetProperty("coordinates")).Should().Equal(coordinates);
        var system = referencing.GetProperty("system");
        new[] { system.GetProperty("type").GetString(), system.GetProperty("id").GetString() }.Should().Equal(crsTypeAndId);
        Strings(Range(coverage).GetProperty("axisNames")).Should().Equal("y", "x");
    }

    [UnitTest]
    public async Task GetCoverageAsync_VariableWithoutBothSpatialAxes_ClaimsNoDomainType()
    {
        var registration = await CreateRegistrationAsync(4326);
        var metadata = registration.Metadata!;
        registration = registration with
        {
            Metadata = metadata with
            {
                SpatialYDimension = null,
                Arrays = [metadata.Arrays[0] with { DimensionNames = ["station", "lon"] }],
            }
        };

        using var coverage = await ReadCoverageJsonAsync(registration);

        coverage.RootElement.GetProperty("domain").TryGetProperty("domainType", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task GetCoverageAsync_SpatialSubset_ServesTheSameAreaInEveryFormat()
    {
        const string subset = "subset=lat(2:4),lon(3:5)";
        var registration = await CreateRegistrationAsync(4326);
        var geoTiffContext = await ExecuteAsync(registration, $"?f=geotiff&{subset}");
        var coverageJsonContext = await ExecuteAsync(registration, $"?f=covjson&{subset}");

        var area = coverageJsonContext.Response.Headers["Content-Bbox"].ToString();
        area.Should().Be("3,2,5,4");
        area.Should().Be(geoTiffContext.Response.Headers["Content-Bbox"].ToString());
        using var coverage = await ReadJsonAsync(coverageJsonContext);
        Values(coverage).Should().Equal(63, 64, 73, 74);
    }

    [UnitTheory]
    [InlineData("subset=Lat(2.5)&subset=Lon(3.5)", new double[] { 73 })]
    [InlineData("subset=lat(9.5:*),lon(*:1.5)", new double[] { 0, 1 })]
    [InlineData("subset=lat(10),lon(10)", new double[] { 9 })]
    [InlineData("subset=y(0),x(0)", new double[] { 90 })]
    [InlineData("subset=lat(10:12),lon(-3:0)", new double[] { 0 })]
    public async Task GetCoverageAsync_PointOrOpenSpatialSubset_SelectsTheCellsItTouches(string subset, double[] expected)
    {
        using var coverage = await ReadCoverageJsonAsync(await CreateRegistrationAsync(4326), "?" + subset);

        Values(coverage).Should().Equal(expected);
    }

    [UnitTheory]
    [InlineData("subset=lat(20:30)")]
    [InlineData("subset=lat(-3:-1)")]
    [InlineData("subset=lat(4:2)")]
    [InlineData("subset=lat(NaN)")]
    [InlineData("subset=lat()")]
    [InlineData("subset=lat(1:2),y(1:2)")]
    public async Task GetCoverageAsync_UnusableSpatialSubset_ReturnsBadRequest(string subset)
    {
        var context = await ExecuteAsync(await CreateRegistrationAsync(4326), "?" + subset);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task GetCoverageAsync_StoreWithAscendingLatitude_SelectsTheRowsOfTheSubset()
    {
        var registration = await CreateRegistrationAsync(4326);
        registration = registration with { Metadata = registration.Metadata! with { YAxisAscending = true } };

        using var coverage = await ReadCoverageJsonAsync(registration, "?subset=lat(2:4),lon(4)");

        Values(coverage).Should().Equal(24, 34);
    }

    [UnitTheory]
    [InlineData("time")]
    [InlineData("t")]
    public async Task GetCoverageAsync_StoreWithATimeAxis_ReferencesItsSpatialAxesWithoutClaimingAGrid(string timeAxis)
    {
        var reader = new InMemoryZarrRangeReader(
            ZarrFixtureBuilder.BuildGroupedWithTime(Root, timeSteps: 2, rows: 4, cols: 4, includeTemporalAttrs: true));
        var registration = await CreateRegistrationAsync(4326);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", Root);
        registration = registration with
        {
            Metadata = metadata with { Arrays = [metadata.Arrays[0] with { DimensionNames = [timeAxis, "y", "x"] }] },
        };

        using var coverage = await ReadJsonAsync(await ExecuteAsync(registration, string.Empty, reader));

        var domain = coverage.RootElement.GetProperty("domain");
        domain.TryGetProperty("domainType", out _).Should().BeFalse("the time axis holds grid indices, not times");
        Strings(domain.GetProperty("referencing")[0].GetProperty("coordinates")).Should().Equal("x", "y");
    }

    [UnitTest]
    public async Task GetCoverageAsync_UnrelatedArrayWithADimensionNamedX_StillAcceptsTheAdvertisedLabel()
    {
        var registration = await CreateRegistrationAsync(3857);
        var metadata = registration.Metadata!;
        var unrelated = metadata.Arrays[0] with { Name = "profile", DimensionNames = ["y", "x"] };
        registration = registration with { Metadata = metadata with { Arrays = [metadata.Arrays[0], unrelated] } };

        var context = await ExecuteAsync(registration, "?f=geotiff&subset=x(2:4),y(3:5)");

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Headers["Content-Bbox"].ToString().Should().Be("2,3,4,5");
    }

    [UnitTheory]
    [InlineData("?f=geotiff&subset=lon(2:4),lat(3:5)")]
    [InlineData("?subset=lon(2:4),lat(3:5)")]
    public async Task GetCoverageAsync_StoredInALatitudeFirstCrs_GivesTheBoxInThatOrder(string query)
    {
        var registration = await CreateRegistrationAsync(4269);

        var context = await ExecuteAsync(registration, query);

        context.Response.Headers["Content-Crs"].ToString().Should().Be("<http://www.opengis.net/def/crs/EPSG/0/4269>");
        context.Response.Headers["Content-Bbox"].ToString().Should().Be("3,2,5,4");
    }

    [UnitTest]
    public async Task GetCoverageAsync_AnotherDimensionNamedX_KeepsTheStoreNames()
    {
        var registration = await CreateRegistrationAsync(4326);
        var metadata = registration.Metadata!;
        registration = registration with
        {
            Metadata = metadata with { SpatialYDimension = null, Arrays = [metadata.Arrays[0] with { DimensionNames = ["x", "lon"] }] },
        };

        using var coverage = await ReadCoverageJsonAsync(registration);

        coverage.RootElement.GetProperty("domain").GetProperty("axes").EnumerateObject()
            .Select(static axis => axis.Name).Should().Equal("x", "lon");
    }

    [UnitTest]
    public async Task GetCoverageAsync_StoreWithoutVariables_ReturnsBadRequest()
    {
        var registration = await CreateRegistrationAsync(4326);
        registration = registration with { Metadata = registration.Metadata! with { Arrays = [] } };

        var context = await ExecuteAsync(registration, "?subset=lat(1:2)");

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task GetCoverageAsync_StoreWithoutGeoreference_SubsetsByGridIndex()
    {
        var registration = await CreateRegistrationAsync(4326);
        registration = registration with { Metadata = registration.Metadata! with { Srid = 0 } };

        using var coverage = await ReadCoverageJsonAsync(registration, "?subset=lat(2:3),lon(4)");

        Values(coverage).Should().Equal(24, 34);
        var domain = coverage.RootElement.GetProperty("domain");
        domain.TryGetProperty("domainType", out _).Should().BeFalse("a CoverageJSON Grid domain requires referencing");
        domain.TryGetProperty("referencing", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task GetCoverageAsync_UnpackedVariableWithFiniteFillValueAndMissingChunk_EmitsNullForFillCells()
    {
        var objects = ZarrFixtureBuilder.BuildGroupedZlib(
            Root, 2, 4, 2, 2, (row, col) => row == 0 && col == 1 ? -9999f : (row * 4) + col + 1, 4326, 0, 0, 4, 2);
        var zarrayKey = Root + "/temperature/.zarray";
        objects[zarrayKey] = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(objects[zarrayKey]).Replace("\"fill_value\":\"NaN\"", "\"fill_value\":-9999", StringComparison.Ordinal));
        objects.Remove(Root + "/temperature/0.1").Should().BeTrue();

        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", Root);
        var registration = CreateRegistrationFromMetadata(metadata);

        using var coverage = await ReadJsonAsync(await ExecuteAsync(registration, string.Empty, reader));

        var values = Range(coverage).GetProperty("values").EnumerateArray()
            .Select(static element => element.ValueKind == JsonValueKind.Null ? (double?)null : element.GetDouble())
            .ToArray();
        values.Should().Equal(1d, null, null, null, 5d, 6d, null, null);
    }

    private static ZarrRegistration CreateRegistrationFromMetadata(ZarrStoreMetadata metadata)
        => new()
        {
            Id = 1,
            LayerId = 1,
            Name = Root,
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = Root,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Metadata = metadata with
            {
                SpatialXDimension = "lon",
                SpatialYDimension = "lat",
                Arrays = [metadata.Arrays[0] with { DimensionNames = ["lat", "lon"] }],
            },
        };

    private static async Task<ZarrRegistration> CreateRegistrationAsync(int srid)
    {
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(CreateReader(srid), "bucket", Root);
        return new ZarrRegistration
        {
            Id = 1,
            LayerId = 1,
            Name = Root,
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = Root,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Metadata = metadata with
            {
                SpatialXDimension = "lon",
                SpatialYDimension = "lat",
                Arrays = [metadata.Arrays[0] with { DimensionNames = ["lat", "lon"] }],
            },
        };
    }

    private static InMemoryZarrRangeReader CreateReader(int srid)
        => new(ZarrFixtureBuilder.BuildGroupedZlib(
            Root, GridSize, GridSize, GridSize, GridSize, (row, column) => (row * GridSize) + column, srid, 0, 0, GridSize, GridSize));

    private static async Task<JsonDocument> ReadCoverageJsonAsync(ZarrRegistration registration, string query = "")
        => await ReadJsonAsync(await ExecuteAsync(registration, query));

    private static async Task<JsonDocument> ReadJsonAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        return JsonDocument.Parse(body);
    }

    private static async Task<HttpContext> ExecuteAsync(
        ZarrRegistration registration, string query, InMemoryZarrRangeReader? reader = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Path = "/ogc/coverages/collections/1/coverage";
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();

        var service = new ZarrCoverageService(
            Substitute.For<IZarrStore>(), new ZarrSubsetReader(), [reader ?? CreateReader(registration.Metadata!.Srid)],
            NullLogger<ZarrCoverageService>.Instance);
        var result = await service.GetCoverageAsync(context, "1", registration, context.Request.Query["f"], CancellationToken.None);
        await result.ExecuteAsync(context);
        return context;
    }

    private static JsonElement Range(JsonDocument coverage)
        => coverage.RootElement.GetProperty("ranges").GetProperty("temperature");

    private static double[] Values(JsonDocument coverage)
        => Range(coverage).GetProperty("values").EnumerateArray().Select(value => value.GetDouble()).ToArray();

    private static string?[] Strings(JsonElement array)
        => array.EnumerateArray().Select(item => item.GetString()).ToArray();
}
