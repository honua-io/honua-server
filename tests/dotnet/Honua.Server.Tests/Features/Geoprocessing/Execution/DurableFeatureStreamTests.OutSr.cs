// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Protocols.GeoServices.GPServer;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class DurableFeatureStreamTests
{
    private const double ExpectedWebMercatorX = 1_335_833.8895192828;
    private const double ExpectedWebMercatorY = 4_028_802.0261344095;

    [UnitTest]
    public async Task GPServerAsyncResult_LargeFeatureStreamWithOutSr3857_ReturnsLinkedUrlAndDownloadsInEpsg3857()
    {
        var produced = await Produce();
        var store = NewStore();
        var gpJob = BuildGpServerOutSrJob(_records["producer"], outSr: "3857", workingSr: "4326");
        _records[gpJob.OperationId] = gpJob;

        var resultResponse = await InvokeGpServerAsyncResultAsync(gpJob, store, maxInlineBytes: 64 * 1024);
        resultResponse.StatusCode.Should().Be(StatusCodes.Status200OK, "large linked stream must not fail with 400 when env:outSR=3857");

        using var resultJson = JsonDocument.Parse(resultResponse.Body);
        resultJson.RootElement.TryGetProperty("error", out _).Should().BeFalse($"unexpected GPServer error: {resultResponse.Body}");
        var url = resultJson.RootElement.GetProperty("value").GetProperty("url").GetString();
        url.Should().Be("https://gis.example/api/geoprocessing/jobs/producer/artifacts/0/content?outSR=3857");

        var download = await DownloadFeatureStreamContentAsync(gpJob, store, queryString: "?outSR=3857");
        download.StatusCode.Should().Be(StatusCodes.Status200OK);
        AssertDownloadedEpsg3857Feature(download.Body);
    }

    [UnitTest]
    public async Task ContentRoute_LargeFeatureStreamWithJobOutSr_HonorsJobOutSrAndRejectsInvalidQueryOutSr()
    {
        var produced = await Produce();
        var store = NewStore();
        var gpJob = BuildGpServerOutSrJob(_records["producer"], outSr: "3857", workingSr: "4326");
        _records[gpJob.OperationId] = gpJob;

        var bareDownload = await DownloadFeatureStreamContentAsync(gpJob, store, queryString: string.Empty);
        bareDownload.StatusCode.Should().Be(StatusCodes.Status200OK);
        AssertDownloadedEpsg3857Feature(bareDownload.Body);

        var invalidDownload = await DownloadFeatureStreamContentAsync(gpJob, store, queryString: "?outSR=not-a-wkid");
        invalidDownload.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static ExecutionJobRecord BuildGpServerOutSrJob(ExecutionJobRecord source, string outSr, string workingSr)
    {
        var parameters = new Dictionary<string, string>(source.Spec.Parameters, StringComparer.Ordinal)
        {
            ["submittedVia"] = "GPServer",
            [GeoprocessingProtocolMetadataKeys.GPServerServiceId] = "analytics",
            [GeoprocessingProtocolMetadataKeys.GPServerTaskName] = "source.geojson",
            [GeoprocessingProtocolMetadataKeys.GPServerOutSr] = outSr,
            [GeoprocessingProtocolMetadataKeys.GPServerWorkingSr] = workingSr,
            [GeoprocessingProtocolMetadataKeys.GPServerOutputNamePrefix + "0"] = "outputFeatureLayer",
        };
        return source with { Spec = source.Spec with { Parameters = parameters } };
    }

    private async Task<(int StatusCode, string Body)> InvokeGpServerAsyncResultAsync(
        ExecutionJobRecord gpJob,
        IGeoprocessingOutputObjectStore store,
        long maxInlineBytes)
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetGPServerJobAsync(gpJob.OperationId, "analytics", "source.geojson", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(gpJob);
        jobService.GetGPServerJobResultsAsync(gpJob.OperationId, "analytics", "source.geojson", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(Package(gpJob.ArtifactReferences[0]));
        await using var app = BuildGpServerResultApp(jobService, store, maxInlineBytes);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(item => item.RoutePattern.RawText!.Contains("/results/{paramName}", StringComparison.Ordinal));
        var context = CreateGpServerResultContext(app.Services);
        await using var body = new MemoryStream();
        context.Response.Body = body;
        await endpoint.RequestDelegate!(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private WebApplication BuildGpServerResultApp(
        IGeoprocessingJobService jobService,
        IGeoprocessingOutputObjectStore store,
        long maxInlineBytes)
    {
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async("analytics", "GPServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(new MetadataV2Service
            {
                PublicName = "analytics",
                Metadata = new MetadataV2ObjectMetadata { Name = "analytics" },
                EnabledProtocols = ["GPServer"],
            }));
        var accessEvaluator = Substitute.For<IAccessPolicyEvaluator>();
        accessEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(AccessDecision.Allowed());
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();
        builder.Services.AddSingleton(jobService).AddSingleton(validator).AddSingleton(accessEvaluator).AddSingleton(store).AddSingleton(_jobs).AddSingleton(Monitor(_staging));
        builder.Services.AddSingleton<IGeoprocessingFeatureStreamReader, GeoprocessingFeatureStreamReader>();
        builder.Services.Configure<GeoprocessingExecutorOptions>(options => options.MaxArtifactBytes = maxInlineBytes);
        var app = builder.Build();
        app.MapGPServerEndpoints();
        return app;
    }

    private static DefaultHttpContext CreateGpServerResultContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gis.example");
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/rest/services/analytics/GPServer/source.geojson/jobs/producer/results/outputFeatureLayer";
        context.Request.RouteValues["serviceId"] = "analytics";
        context.Request.RouteValues["taskName"] = "source.geojson";
        context.Request.RouteValues["jobId"] = "producer";
        context.Request.RouteValues["paramName"] = "outputFeatureLayer";
        return context;
    }

    private async Task<(int StatusCode, string Body)> DownloadFeatureStreamContentAsync(
        ExecutionJobRecord job,
        IGeoprocessingOutputObjectStore store,
        string queryString)
    {
        await using var app = BuildContentApp(job, store);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Single();
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = app.Services, Response = { Body = body } };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/geoprocessing/jobs/producer/artifacts/0/content";
        context.Request.QueryString = new QueryString(queryString);
        context.Request.RouteValues["jobId"] = "producer";
        context.Request.RouteValues["artifactIndex"] = "0";

        await endpoint.RequestDelegate!(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private void AssertDownloadedEpsg3857Feature(string body)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var spatialReference = FeatureArtifactSpatialReference.ReadOrUnknown(root);
        spatialReference.Should().NotBeNull();
        spatialReference!.State.Should().Be("known");
        spatialReference.Srid.Should().Be(3857);

        var feature = root.GetProperty("features")[0];
        feature.GetProperty("properties").GetProperty("payload").GetString().Should().Be(_payload);
        var coords = feature.GetProperty("geometry").GetProperty("coordinates");
        coords[0].GetDouble().Should().BeApproximately(ExpectedWebMercatorX, 0.01);
        coords[1].GetDouble().Should().BeApproximately(ExpectedWebMercatorY, 0.01);
    }
}
