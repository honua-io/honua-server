// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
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

public sealed class Wcs20NonNativeSubsetTests
{
    private const int NativeSrid = 32610;

    // 20000 x 20000 cells of 10 m: far over the per-axis output limit as a whole grid.
    private static readonly RasterExtent NativeExtent = new()
    {
        XMin = 500000,
        YMin = 4000000,
        XMax = 700000,
        YMax = 4200000,
        Srid = NativeSrid
    };

    private readonly IRasterStore _store = Substitute.For<IRasterStore>();
    private readonly ICoordinateTransformService _transforms = Substitute.For<ICoordinateTransformService>();

    public Wcs20NonNativeSubsetTests()
    {
        _store.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<RasterInfo?>(new RasterInfo
            {
                Id = call.ArgAt<int>(0),
                LayerId = call.ArgAt<int>(0),
                Name = "utm-imagery",
                Width = 20000,
                Height = 20000,
                BandCount = 1,
                PixelType = "8BUI",
                Srid = NativeSrid,
                Extent = NativeExtent,
                GeoTransform = [500000, 10, 0, 4200000, 0, -10],
            }));
        _store.ExportImageAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new RasterResult
            {
                Data = [0x89, 0x50, 0x4e, 0x47],
                ContentType = "image/png",
                Width = 50,
                Height = 50,
                Srid = NativeSrid
            }));
#pragma warning disable CA2012
        _transforms.TransformExtentAsync(
                Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(), Arg.Any<double>(),
                4326, NativeSrid, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<(double MinX, double MinY, double MaxX, double MaxY)?>(
                (600000d, 4100000d, 601000d, 4101000d)));
#pragma warning restore CA2012
    }

    [UnitTest]
    public async Task GetCoverage_GeographicSubsetOfLargeProjectedRaster_ScalesTheTrimmedGrid()
    {
        var (status, body) = await ExecuteAsync(
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1&COVERAGEID=coverage_1&FORMAT=image/png" +
            "&SUBSET=Long(-122.9,-122.89)&SUBSET=Lat(36.2,36.21)" +
            "&SUBSETTINGCRS=http://www.opengis.net/def/crs/EPSG/0/4326&SCALEFACTOR=0.5");

        status.Should().Be(StatusCodes.Status200OK, body);
        await _store.Received(1).ExportImageAsync(
            Arg.Any<int>(),
            Arg.Any<long>(),
            Arg.Is<RasterQuery>(query => query.OutputWidth == 50 && query.OutputHeight == 50),
            Arg.Any<CancellationToken>());
    }

    private async Task<(int Status, string Body)> ExecuteAsync(string queryString)
    {
        var handler = CreateHandler();
        await using var provider = CreateRequestServices();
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

    private Wcs20Handler CreateHandler()
    {
        var crs = Substitute.For<ICrsRegistry>();
#pragma warning disable CA2012
        crs.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
#pragma warning restore CA2012
        return new Wcs20Handler(
            new TestMetadataV2GraphProvider(Wcs20HardeningTests.CreateSecuredImageryGraph()),
            new Wcs20CoverageBackend(new Wcs20CoverageBackendDependencies
            {
                RasterStore = _store,
                ZarrStore = Substitute.For<IZarrStore>(),
                ZarrRasterSliceReader = Substitute.For<IZarrRasterSliceReader>(),
            }),
            crs,
            Substitute.For<ILogger<Wcs20Handler>>());
    }

    private ServiceProvider CreateRequestServices()
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("local");
        return new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(tenant)
            .AddSingleton(_transforms)
            .BuildServiceProvider();
    }
}
