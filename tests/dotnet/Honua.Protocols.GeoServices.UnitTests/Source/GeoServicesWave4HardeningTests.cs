// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.MultiTenancy;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

public sealed class GeoServicesWave4HardeningTests
{
    [UnitTest]
    public async Task ImageServerRasterMetadataHandler_CancelledCallerToken_PropagatesCancellation()
    {
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns<Honua.Core.Features.Metadata.Domain.V2.MetadataV2GraphSnapshot>(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                throw new InvalidOperationException("unexpected");
            });
        var handler = new ImageServerRasterMetadataHandler(
            graphProvider,
            Substitute.For<IRasterStore>(),
            NullLogger<ImageServerRasterMetadataHandler>.Instance);
        var context = new DefaultHttpContext();

        var act = async () => await handler.GetStatisticsAsync(context, 1, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task ImageServerRasterMetadataHandler_GetStatistics_RestoresTenantScopeInBackfill()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.ListRastersAsync(1, Arg.Any<CancellationToken>())
            .Returns(new[] { ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) });
        string? observedTenant = null;
        var services = new ServiceCollection();
        services.AddScoped<RequestTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<RequestTenantContext>());
        services.AddScoped<IRasterStore>(sp =>
        {
            var scopedStore = Substitute.For<IRasterStore>();
            scopedStore.GetStatisticsAsync(1, Arg.Any<long>(), Arg.Any<int[]?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    observedTenant = sp.GetRequiredService<RequestTenantContext>().TenantId;
                    return new[] { new RasterStatistics { Band = 1, MinValue = double.NaN, MaxValue = 10, MeanValue = 5, StandardDeviation = double.PositiveInfinity, ValidPixelCount = 4 } };
                });
            return scopedStore;
        });
        await using var provider = services.BuildServiceProvider();
        await using var requestScope = provider.CreateAsyncScope();
        requestScope.ServiceProvider.GetRequiredService<RequestTenantContext>().Set("tenant-alpha", TenantContextSource.Claim);
        var context = new DefaultHttpContext { RequestServices = requestScope.ServiceProvider };
        var handler = new ImageServerRasterMetadataHandler(
            graphProvider, rasterStore, NullLogger<ImageServerRasterMetadataHandler>.Instance);

        var result = await handler.GetStatisticsAsync(context, 1, CancellationToken.None);

        observedTenant.Should().Be("tenant-alpha");
        var payload = result.Should().BeOfType<JsonHttpResult<StatisticsResourceResponse>>().Which.Value!;
        payload.Statistics.Should().ContainSingle();
        payload.Statistics[0].Min.Should().Be(0);
        payload.Statistics[0].StandardDeviation.Should().Be(0);
    }

    [UnitTest]
    public void GPServerValidateJobBinding_CrossProtocolAccess_IsRejectedExceptRoutingAlias()
    {
        var ogcJob = CreateJob("OgcProcesses", "FindClosestFacilities");
        var gpContext = new DefaultHttpContext();
        GPServerEndpoints.ValidateJobBinding(
            gpContext, NullLogger.Instance, ogcJob, "routing", "FindClosestFacilities")
            .Should().NotBeNull();

        var nonRoutingNaJob = CreateJob("NAServer", "Buffer");
        GPServerEndpoints.ValidateJobBinding(
            gpContext, NullLogger.Instance, nonRoutingNaJob, "routing", "Buffer")
            .Should().NotBeNull();

        var naRoutingJob = CreateJob("NAServer", "FindClosestFacilities");
        GPServerEndpoints.ValidateJobBinding(
            gpContext, NullLogger.Instance, naRoutingJob, "routing", "FindClosestFacilities")
            .Should().BeNull();

        var naContext = new DefaultHttpContext();
        var previous = GPServerEndpoints.SetRequiredProtocol(naContext, "NAServer");
        try
        {
            GPServerEndpoints.ValidateJobBinding(
                naContext, NullLogger.Instance, naRoutingJob, "routing", "FindClosestFacilities")
                .Should().BeNull();
            GPServerEndpoints.ValidateJobBinding(
                naContext, NullLogger.Instance, ogcJob, "routing", "FindClosestFacilities")
                .Should().NotBeNull();
        }
        finally
        {
            GPServerEndpoints.SetRequiredProtocol(naContext, previous);
        }
    }

    private static ExecutionJobRecord CreateJob(string submittedVia, string taskName)
        => new()
        {
            OperationId = "job-na-1",
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = "in-process",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = taskName,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["submittedVia"] = submittedVia,
                    [GeoprocessingProtocolMetadataKeys.GPServerServiceId] = "routing",
                    [GeoprocessingProtocolMetadataKeys.GPServerTaskName] = taskName
                }
            },
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    [UnitTest]
    public async Task ComputeHistogramsAsync_SkipsStatisticsStoreCallsAndRejectsUnsupportedMosaicOrdering()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var first = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { Id = 10 };
        var second = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { Id = 20 };
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { first, second });
        rasterStore.GetMosaicHistogramsAsync(
                1, Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(), Arg.Any<int[]?>(), Arg.Any<int>(),
                Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { new RasterHistogram { Band = 1, BinCount = 2, Min = 0, Max = 10, Counts = [2, 3] } });

        var handler = new ImageServerStatisticsHistogramsHandler(
            graphProvider, rasterStore, NullLogger<ImageServerStatisticsHistogramsHandler>.Instance);

        var okContext = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/computeHistograms");
        var okResult = await handler.ComputeHistogramsAsync(
            okContext, 1, new Dictionary<string, StringValues>(), CancellationToken.None);
        okResult.Should().BeOfType<JsonHttpResult<ComputeHistogramsResponse>>();
        await rasterStore.DidNotReceiveWithAnyArgs().GetMosaicStatisticsAsync(default, default!, default, default, default, default);

        var badContext = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/computeHistograms");
        var orderedValues = new Dictionary<string, StringValues>
        {
            ["mosaicRule"] = """{"mosaicMethod":"esriMosaicNorthwest"}"""
        };
        var rejected = await handler.ComputeHistogramsAsync(badContext, 1, orderedValues, CancellationToken.None);
        badContext.Response.Body = new MemoryStream();
        await rejected.ExecuteAsync(badContext);
        badContext.Response.Body.Position = 0;
        var body = await new StreamReader(badContext.Response.Body).ReadToEndAsync();
        body.Should().Contain("\"code\":501");
    }

    [UnitTest]
    public async Task ComputeClassStatisticsAsync_NonDefaultMultiRasterMosaicOrdering_ReturnsNotImplemented()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var first = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { Id = 10 };
        var second = ImageServerTestFixtures.CreateSmallRasterInfo(bandCount: 1) with { Id = 20 };
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { first, second });
        var handler = new ImageServerComputeClassStatisticsHandler(
            graphProvider,
            rasterStore,
            new RasterClassStatisticsAnalyzer(rasterStore),
            Options.Create(new ImageServerClassStatisticsOptions()),
            NullLogger<ImageServerComputeClassStatisticsHandler>.Instance);
        var context = ImageServerTestFixtures.CreateContext("/rest/services/1/ImageServer/computeClassStatistics");
        var values = new Dictionary<string, StringValues>
        {
            ["classDescriptions"] = """{"classes":[{"id":1,"name":"veg","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}}]}""",
            ["mosaicRule"] = """{"mosaicMethod":"esriMosaicNorthwest"}"""
        };

        var result = await handler.ComputeAsync(context, 1, values, CancellationToken.None);

        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        body.Should().Contain("\"code\":501");
    }

    [UnitTest]
    public void ImageServerParsers_NonFiniteJsonNumbers_AreRejected()
    {
        ImageServerGeometryHelpers.TryGetEnvelope("""{"xmin":1e400,"ymin":0,"xmax":10,"ymax":10}""", out _, out _)
            .Should().BeFalse();
        ImageServerMultidimensionalDefinition.TryParse(
            """[{"dimensionName":"StdZ","values":[1e400]}]""", out _, out _)
            .Should().BeFalse();
    }
}
