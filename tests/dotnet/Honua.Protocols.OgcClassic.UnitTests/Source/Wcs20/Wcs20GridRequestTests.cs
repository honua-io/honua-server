// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Classic.Wcs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wcs20;

public sealed class Wcs20GridRequestTests
{
    private const string GetCoverage20 =
        "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1&COVERAGEID=coverage_1&FORMAT=image/tiff";
    private const string GeographicTrim =
        "&SUBSET=Long(10,11)&SUBSET=Lat(50,51)&SUBSETTINGCRS=http://www.opengis.net/def/crs/EPSG/0/4326";

    private static readonly XNamespace Gml = "http://www.opengis.net/gml/3.2";
    private static readonly XNamespace Gml10 = "http://www.opengis.net/gml";
    private static readonly XNamespace Wcs10 = "http://www.opengis.net/wcs";

    private readonly IRasterStore _store = Substitute.For<IRasterStore>();
    private readonly FixedTransforms _transforms = new();
    private RasterQuery? _exported;
    private byte[] _exportedData = [1];

    [UnitTheory]
    [InlineData(3035)]
    [InlineData(2193)]
    [InlineData(4269)]
    [InlineData(6318)]
    public async Task DescribeCoverage_NorthingFirstCrs_WritesPositionsInTheAxisOrderOfTheCrs(int srid)
    {
        var description = await DescribeAsync(srid);

        description.Envelope.Should().Be(("y x", "3000 400", "3200 700"));
        description.Origin.Should().Be("3195 405");
        description.OffsetVectors.Should().Equal("0 10", "-10 0");
        description.GridAxisLabels.Should().Be("x y", "the grid axes stay columns, rows");
    }

    [UnitTheory]
    [InlineData(4326)]
    [InlineData(3857)]
    [InlineData(32632)]
    public async Task DescribeCoverage_EastingFirstCrs_WritesEastingFirst(int srid)
    {
        var description = await DescribeAsync(srid);

        description.Envelope.Should().Be(("x y", "400 3000", "700 3200"));
        description.Origin.Should().Be("405 3195");
        description.OffsetVectors.Should().Equal("10 0", "0 -10");
    }

    [UnitTheory]
    [InlineData("&SCALESIZE=x(15)", 15, 20)]
    [InlineData("&SCALESIZE=y(5)", 30, 5)]
    [InlineData("&SCALEEXTENT=x(0:14),y(0:9)", 15, 10)]
    [InlineData("&SCALEEXTENT=x(0,14),y(0,9)", 15, 10)]
    [InlineData("&SUBSET=E(455)&SCALEFACTOR=1", 1, 20)]
    [InlineData("&SUBSET=E(455)&SUBSET=N(3055)&SCALEFACTOR=1", 1, 1)]
    public async Task GetCoverage_ScaledGrid_HasTheRequestedSize(string parameters, int width, int height)
    {
        SetCoverage(32632);

        (await ExecuteAsync(GetCoverage20 + parameters)).Status.Should().Be(StatusCodes.Status200OK);

        (_exported!.Value.OutputWidth, _exported.Value.OutputHeight).Should().Be((width, height));
    }

    [UnitTheory]
    [InlineData("", 4326)]
    [InlineData("&OUTPUTCRS=http://www.opengis.net/def/crs/EPSG/0/32632", 32632)]
    public async Task GetCoverage_SubsettingCrsWithoutOutputCrs_AnswersInTheSubsettingCrs(string parameters, int outputSrid)
    {
        SetCoverage(32632);
        _transforms.QueryExtent = QueryExtentTransform.Within((450, 3050, 500, 3100));

        (await ExecuteAsync(GetCoverage20 + GeographicTrim + parameters)).Status.Should().Be(StatusCodes.Status200OK);

        _exported!.Value.OutputSrid.Should().Be(outputSrid);
        _exported.Value.ClipRegion!.Value.WholeCells.Should().BeTrue();
    }

    [UnitTest]
    public async Task GetCoverage_TrimAroundTheWholeCoverage_ReadsTheCoverageUntrimmed()
    {
        SetCoverage(32632);
        _transforms.QueryExtent = QueryExtentTransform.Within((0, 0, 9000, 9000));

        (await ExecuteAsync(GetCoverage20 + GeographicTrim)).Status.Should().Be(StatusCodes.Status200OK);

        _exported!.Value.ClipRegion.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetCoverage_ProjectedTrimOutsideTheCoverage_IsAnInvalidSubset(bool insideAreaOfUse)
    {
        SetCoverage(32632);
        _transforms.QueryExtent = insideAreaOfUse
            ? QueryExtentTransform.Within((800, 3050, 900, 3100))
            : QueryExtentTransform.Outside;

        var (status, body) = await ExecuteAsync(GetCoverage20 + GeographicTrim);

        status.Should().Be(StatusCodes.Status404NotFound, body);
        body.Should().Contain("InvalidSubsetting");
        _exported.Should().BeNull();
    }

    [UnitTest]
    public async Task GetCoverage_TrimWithoutCells_IsNotAnEmptySuccess()
    {
        SetCoverage(32632);
        _exportedData = [];

        var (status, body) = await ExecuteAsync(GetCoverage20 + "&SUBSET=E(450,460)");

        status.Should().Be(StatusCodes.Status404NotFound, body);
        body.Should().Contain("InvalidSubsetting");
    }

    [UnitTest]
    public async Task GetCoverage10_ResolutionWithResponseCrs_IsMeasuredInTheResponseCrs()
    {
        SetCoverage(32632);
        _transforms.Extent = (10, 50, 12, 51);

        var (status, body) = await ExecuteAsync(
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=1.0.0&COVERAGE=coverage_1&FORMAT=GeoTIFF" +
            "&CRS=EPSG:32632&BBOX=400,3000,700,3200&RESPONSE_CRS=EPSG:4326&RESX=0.1&RESY=0.1");

        status.Should().Be(StatusCodes.Status200OK, body);
        (_exported!.Value.OutputWidth, _exported.Value.OutputHeight).Should().Be((20, 10));
    }

    [UnitTheory]
    [InlineData("GetCapabilities")]
    [InlineData("DescribeCoverage&COVERAGE=coverage_1")]
    public async Task Metadata10_ProjectedCoverage_HasALonLatEnvelope(string operation)
    {
        SetCoverage(32632);
        _transforms.Extent = (10, 50, 12, 51);

        var (status, body) = await ExecuteAsync("?SERVICE=WCS&VERSION=1.0.0&REQUEST=" + operation);

        status.Should().Be(StatusCodes.Status200OK, body);
        XDocument.Parse(body).Descendants(Wcs10 + "lonLatEnvelope").Should().ContainSingle()
            .Which.Elements(Gml10 + "pos").Select(pos => pos.Value).Should().Equal("10 50", "12 51");
    }

    private async Task<((string? Labels, string Lower, string Upper) Envelope, string Origin, string[] OffsetVectors, string GridAxisLabels)>
        DescribeAsync(int srid)
    {
        SetCoverage(srid);
        var (status, body) = await ExecuteAsync(
            "?SERVICE=WCS&REQUEST=DescribeCoverage&VERSION=2.0.1&COVERAGEID=coverage_1");
        status.Should().Be(StatusCodes.Status200OK, body);
        var document = XDocument.Parse(body);
        var envelope = document.Descendants(Gml + "Envelope").Single();
        return (
            (envelope.Attribute("axisLabels")?.Value, envelope.Element(Gml + "lowerCorner")!.Value, envelope.Element(Gml + "upperCorner")!.Value),
            document.Descendants(Gml + "pos").Single().Value,
            [.. document.Descendants(Gml + "offsetVector").Select(vector => vector.Value)],
            document.Descendants(Gml + "axisLabels").Single().Value);
    }

    // 30 columns and 20 rows of 10 units.
    private void SetCoverage(int srid)
    {
        var extent = new RasterExtent { XMin = 400, YMin = 3000, XMax = 700, YMax = 3200, Srid = srid };
        _store.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<RasterInfo?>(new RasterInfo
            {
                Id = call.ArgAt<int>(0),
                LayerId = call.ArgAt<int>(0),
                Name = "grid",
                Width = 30,
                Height = 20,
                BandCount = 1,
                PixelType = "8BUI",
                Srid = srid,
                Extent = extent,
                GeoTransform = [400, 10, 0, 3200, 0, -10],
            }));
        _store.ExportImageAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _exported = call.ArgAt<RasterQuery>(2);
                return Task.FromResult(new RasterResult
                {
                    Data = _exportedData,
                    ContentType = "image/tiff",
                    Width = 1,
                    Height = 1,
                    Srid = srid
                });
            });
    }

    private async Task<(int Status, string Body)> ExecuteAsync(string queryString)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("local");
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(tenant)
            .AddSingleton<ICoordinateTransformService>(_transforms)
            .BuildServiceProvider();
        var crs = Substitute.For<ICrsRegistry>();
#pragma warning disable CA2012
        crs.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
#pragma warning restore CA2012
        var handler = new Wcs20Handler(
            new TestMetadataV2GraphProvider(Wcs20HardeningTests.CreateSecuredImageryGraph()),
            new Wcs20CoverageBackend(new Wcs20CoverageBackendDependencies
            {
                RasterStore = _store,
                ZarrStore = Substitute.For<IZarrStore>(),
                ZarrRasterSliceReader = Substitute.For<IZarrRasterSliceReader>(),
            }),
            crs,
            Substitute.For<ILogger<Wcs20Handler>>());
        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "reader")], "test"))
        };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("wcs.test");
        context.Request.Path = "/ogc/wcs/imagery";
        context.Request.QueryString = new QueryString(queryString);
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleAsync(context, Wcs20RouteScope.ForService("imagery"));
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    private sealed class FixedTransforms : ICoordinateTransformService
    {
        public QueryExtentTransform QueryExtent { get; set; }

        public (double MinX, double MinY, double MaxX, double MaxY)? Extent { get; set; }

        public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
            double minX, double minY, double maxX, double maxY, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Extent);

        public ValueTask<QueryExtentTransform> TransformQueryExtentAsync(
            double minX, double minY, double maxX, double maxY, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(QueryExtent);

        public ValueTask<(double X, double Y)?> TransformPointAsync(
            double x, double y, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double X, double Y)?>(null);
    }
}
