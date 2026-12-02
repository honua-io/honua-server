// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Coverages.Handlers;
using Honua.Protocols.Ogc.Classic.Wcs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.OgcApiCoverages)]
[Operation(Operations.Query)]
public sealed class RasterAdmissionSurfaceTests
{
    [UnitTest]
    public async Task TryAdmit_OgcCoveragesBudgetBreach_Returns413ProblemDetailsWithBudgetMetadata()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 1_000
        });
        var context = CreateHttpContext(policy, "/ogc/coverages/collections/1/coverage");

        var (lease, error) = RasterAdmissionHttpResults.TryAdmit(context, new RasterWorkEstimate
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            OutputCells = 10_000,
            DecodedBytes = 40_000,
            PromotionProcessId = "raster.resample"
        });

        lease.Should().BeNull();
        error.Should().NotBeNull();
        await error!.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.ContentType.Should().StartWith("application/problem+json");
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(413);
        root.GetProperty("code").GetString().Should().Be("RASTER_BUDGET_EXCEEDED");
        root.GetProperty("surface").GetString().Should().Be("ogc-coverages");
        root.GetProperty("dimension").GetString().Should().Be("maxOutputCells");
        root.GetProperty("requested").GetInt64().Should().Be(10_000);
        root.GetProperty("limit").GetInt64().Should().Be(1_000);
        root.GetProperty("promotion").GetProperty("processId").GetString().Should().Be("raster.resample");
        root.GetProperty("promotion").GetProperty("submitUrl").GetString()
            .Should().Be("/ogc/processes/processes/raster.resample/execution");
    }

    [UnitTest]
    public async Task TryAcquireCoverageRenderLeaseAsync_WhenLimiterWaitCancelled_ReleasesAdmissionSlot()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 1,
            MaxConcurrentPerTenant = 1
        });
        using var limiter = new RasterRenderCapacityLimiter(maxConcurrentRenders: 1, maxReservedBytes: 1024 * 1024, acquireTimeout: TimeSpan.FromSeconds(5));
        await using var held = await limiter.TryAcquireAsync(4, 4, CancellationToken.None);
        held.Should().NotBeNull();

        var context = CreateHttpContext(policy, "/ogc/coverages/collections/1/coverage", limiter);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => OgcCoveragesHandler.TryAcquireCoverageRenderLeaseAsync(context, (4, 4), cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        var (lease, error) = RasterAdmissionHttpResults.TryAdmit(context, new RasterWorkEstimate
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            OutputCells = 16,
            DecodedBytes = 64
        });
        using (lease)
        {
            error.Should().BeNull();
            lease.Should().NotBeNull();
        }
    }

    [UnitTest]
    public async Task TryAdmit_ConcurrencySaturated_Returns429WithRetryAfterHeader()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 1,
            MaxConcurrentPerTenant = 1,
            ConcurrencyRetryAfterSeconds = 7
        });
        var context1 = CreateHttpContext(policy, "/api/v1/cloud-rasters/1/tiles/WebMercatorQuad/8/0/0.png");
        var context2 = CreateHttpContext(policy, "/api/v1/cloud-rasters/1/tiles/WebMercatorQuad/8/0/1.png");
        var estimate = new RasterWorkEstimate
        {
            Surface = RasterSurface.Cog,
            Operation = "tile",
            OutputCells = 256,
            DecodedBytes = 1024
        };

        var (lease1, error1) = RasterAdmissionHttpResults.TryAdmit(context1, estimate);
        error1.Should().BeNull();
        using (lease1)
        {
            var (lease2, error2) = RasterAdmissionHttpResults.TryAdmit(context2, estimate);
            lease2.Should().BeNull();
            error2.Should().NotBeNull();
            await error2!.ExecuteAsync(context2);

            context2.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
            context2.Response.Headers.RetryAfter.ToString().Should().Be("7");
        }
    }

    [UnitTest]
    public async Task Wcs20CoverageBackend_ExceedsStaticBudget_RejectsBeforeRasterStoreCall()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        var zarrStore = Substitute.For<IZarrStore>();
        var sliceReader = Substitute.For<IZarrRasterSliceReader>();
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 1_000
        });
        var backend = new Wcs20CoverageBackend(new Wcs20CoverageBackendDependencies
        {
            RasterStore = rasterStore,
            ZarrStore = zarrStore,
            ZarrRasterSliceReader = sliceReader,
            AdmissionPolicy = policy
        });

        var act = () => backend.ExportImageAsync(
            layerId: 1,
            rasterId: 10,
            new RasterQuery { OutputWidth = 100, OutputHeight = 100 },
            CancellationToken.None);

        var ex = await act.Should().ThrowAsync<RasterAdmissionRejectedException>();
        ex.Which.Decision.StatusCode.Should().Be(413);
        ex.Which.Decision.Breach!.Dimension.Should().Be("maxOutputCells");
        await rasterStore.DidNotReceiveWithAnyArgs()
            .ExportImageAsync(default, default, default, default);
    }

    [UnitTest]
    public async Task TryAcquireCoverageRenderLeaseAsync_UnderMemoryPressure_Returns503AndReleasesRasterAdmissionSlot()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 1,
            MaxConcurrentPerTenant = 1
        });
        using var gate = CreatePressuredHeavyWorkGate(retryAfterSeconds: 6);
        var context = CreateHttpContextWithGate(policy, "/ogc/coverages/collections/1/coverage", gate);

        var (lease, error) = await OgcCoveragesHandler.TryAcquireCoverageRenderLeaseAsync(
            context, (16, 16), CancellationToken.None);

        lease.Should().BeNull();
        error.Should().NotBeNull();
        await error!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("6");

        var (followUpLease, followUpError) = RasterAdmissionHttpResults.TryAdmit(context, new RasterWorkEstimate
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            OutputCells = 16,
            DecodedBytes = 64
        });
        using (followUpLease)
        {
            followUpError.Should().BeNull();
            followUpLease.Should().NotBeNull();
        }
    }

    private static HeavyWorkAdmissionGate CreatePressuredHeavyWorkGate(int retryAfterSeconds)
    {
        var probe = Substitute.For<IMemoryPressureProbe>();
        probe.Sample().Returns(new MemoryPressureSnapshot(920_000_000, 1_000_000_000));
        return new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions
            {
                MaxConcurrentOperations = 2,
                MemoryHighWaterMarkRatio = 0.85,
                MemoryPressureRetryAfterSeconds = retryAfterSeconds
            },
            probe);
    }

    private static DefaultHttpContext CreateHttpContextWithGate(
        IRasterAdmissionPolicy policy,
        string path,
        HeavyWorkAdmissionGate gate)
    {
        var services = new ServiceCollection();
        services.AddSingleton(policy);
        services.AddSingleton(gate);
        services.AddLogging();
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static DefaultHttpContext CreateHttpContext(
        IRasterAdmissionPolicy policy,
        string path,
        RasterRenderCapacityLimiter? limiter = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(policy);
        if (limiter is not null)
        {
            services.AddSingleton(limiter);
        }

        services.AddLogging();
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }
}
