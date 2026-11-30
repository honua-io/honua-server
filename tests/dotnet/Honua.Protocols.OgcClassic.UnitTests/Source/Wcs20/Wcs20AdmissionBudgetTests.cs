// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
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

public sealed class Wcs20AdmissionBudgetTests
{
    [UnitTest]
    public async Task GetCoverage_Wcs20ExceedsOutputCells_Returns413AndSkipsStoreExport()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 8
        });
        var harness = CreateHarness(policy, bandCount: 1);

        var (status, body, _) = await ExecuteAsync(
            harness,
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1&COVERAGEID=coverage_1&FORMAT=image/png");

        status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        body.Should().Contain("ExceptionReport");
        body.Should().Contain("maxOutputCells");
        await harness.Store.DidNotReceiveWithAnyArgs()
            .ExportImageAsync(default, default, default, default);
    }

    [UnitTest]
    public async Task GetCoverage_Wcs20ExceedsMaxBands_Returns413AndSkipsStoreExport()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxBands = 2
        });
        var harness = CreateHarness(policy, bandCount: 4);

        var (status, body, _) = await ExecuteAsync(
            harness,
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1&COVERAGEID=coverage_1&FORMAT=image/png");

        status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        body.Should().Contain("ExceptionReport");
        body.Should().Contain("maxBands");
        await harness.Store.DidNotReceiveWithAnyArgs()
            .ExportImageAsync(default, default, default, default);
    }

    [UnitTest]
    public async Task GetCoverage_Wcs10ExceedsOutputCells_Returns413ServiceException()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 8
        });
        var harness = CreateHarness(policy, bandCount: 1);

        var (status, body, _) = await ExecuteAsync(
            harness,
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=1.0.0&COVERAGE=coverage_1&CRS=EPSG:4326&BBOX=0,0,4,4&WIDTH=4&HEIGHT=4&FORMAT=image/png");

        status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        body.Should().Contain("ServiceExceptionReport");
        body.Should().Contain("maxOutputCells");
        await harness.Store.DidNotReceiveWithAnyArgs()
            .ExportImageAsync(default, default, default, default);
    }

    [UnitTest]
    public async Task GetCoverage_BackendThrowsAdmissionRejected_Returns413Not500()
    {
        var backendPolicy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 8
        });
        var harness = CreateHarness(handlerPolicy: null, bandCount: 1, backendPolicy: backendPolicy);

        var (status, body, _) = await ExecuteAsync(
            harness,
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1&COVERAGEID=coverage_1&SCALESIZE=x(4),y(4)&FORMAT=image/png");

        status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        body.Should().Contain("ExceptionReport");
        body.Should().Contain("maxOutputCells");
        await harness.Store.DidNotReceiveWithAnyArgs()
            .ExportImageAsync(default, default, default, default);
    }

    [UnitTest]
    public async Task GetCoverage_ConcurrencySaturated_Returns429WithRetryAfter()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 1,
            MaxConcurrentPerTenant = 1,
            ConcurrencyRetryAfterSeconds = 9
        });
        using var held = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.Wcs,
            Operation = "get-coverage",
            OutputCells = 4,
            DecodedBytes = 16
        });
        held.IsAdmitted.Should().BeTrue();
        var harness = CreateHarness(policy, bandCount: 1);

        var (status, body, headers) = await ExecuteAsync(
            harness,
            "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=2.0.1&COVERAGEID=coverage_1&FORMAT=image/png");

        status.Should().Be(StatusCodes.Status429TooManyRequests);
        body.Should().Contain("ExceptionReport");
        headers.RetryAfter.ToString().Should().Be("9");
    }

    private static WcsHarness CreateHarness(
        IRasterAdmissionPolicy? handlerPolicy,
        int bandCount,
        IRasterAdmissionPolicy? backendPolicy = null)
    {
        var store = CreateRasterStore(bandCount);
        var crs = Substitute.For<ICrsRegistry>();
#pragma warning disable CA2012
        crs.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
#pragma warning restore CA2012
        var effectiveBackendPolicy = backendPolicy ?? handlerPolicy;
        var backend = new Wcs20CoverageBackend(new Wcs20CoverageBackendDependencies
        {
            RasterStore = store,
            ZarrStore = Substitute.For<IZarrStore>(),
            ZarrRasterSliceReader = Substitute.For<IZarrRasterSliceReader>(),
            AdmissionPolicy = effectiveBackendPolicy
        });
        var handler = new Wcs20Handler(
            new TestMetadataV2GraphProvider(Wcs20HardeningTests.CreateSecuredImageryGraph()),
            backend,
            crs,
            Substitute.For<ILogger<Wcs20Handler>>());
        return new WcsHarness(handler, store, handlerPolicy);
    }

    private static async Task<(int Status, string Body, IHeaderDictionary Headers)> ExecuteAsync(
        WcsHarness harness,
        string queryString)
    {
        await using var provider = BuildServiceProvider(harness.HandlerPolicy);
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

        var result = await harness.Handler.HandleAsync(context, Wcs20RouteScope.ForService("imagery"));
        await result.ExecuteAsync(context);
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        return (context.Response.StatusCode, body, context.Response.Headers);
    }

    private static IRasterStore CreateRasterStore(int bandCount)
    {
        var store = Substitute.For<IRasterStore>();
        var extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 4, YMax = 4, Srid = 4326 };
        store.GetPrimaryRasterInfoAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<RasterInfo?>(new RasterInfo
            {
                Id = call.ArgAt<int>(0),
                LayerId = call.ArgAt<int>(0),
                Name = "admission-fixture",
                Width = 4,
                Height = 4,
                BandCount = bandCount,
                PixelType = "8BUI",
                Srid = 4326,
                Extent = extent,
                GeoTransform = [0, 1, 0, 4, 0, -1],
            }));
        store.ExportImageAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new RasterResult { Data = [0x89, 0x50, 0x4e, 0x47], ContentType = "image/png", Width = 4, Height = 4, Srid = 4326, Extent = extent }));
        return store;
    }

    private static ServiceProvider BuildServiceProvider(IRasterAdmissionPolicy? admissionPolicy)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("local");
        var services = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(tenant);
        if (admissionPolicy is not null)
        {
            services.AddSingleton(admissionPolicy);
        }

        return services.BuildServiceProvider();
    }

    private sealed record WcsHarness(Wcs20Handler Handler, IRasterStore Store, IRasterAdmissionPolicy? HandlerPolicy);
}
