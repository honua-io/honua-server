// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.Protocols.Ogc.Api.Processes;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Processes;

[Trait("Tier", "Fast")]
public sealed class ProcessEndpointsAdmissionTests
{
    private const string BufferExecutionBody = """
        {"inputs":{"plan":{"planId":"p1","steps":[{"stepId":"s1","kind":"geoprocess","processId":"geometry.buffer","inputs":{"wkb":"AQEAAAAAAAAAAAAAAAAAAAAAAAAA","srid":"4326","distance":"10"}}]}}}
        """;

    [Theory]
    [InlineData(ExecutionAdmissionOutcome.Throttled, StatusCodes.Status429TooManyRequests, "Too many requests")]
    [InlineData(ExecutionAdmissionOutcome.Denied, StatusCodes.Status503ServiceUnavailable, "Service unavailable")]
    public async Task ExecuteProcess_AdmissionRejection_MapsOutcomeToExpectedStatusAndRetryAfter(
        ExecutionAdmissionOutcome outcome,
        int expectedStatus,
        string expectedTitle)
    {
        var app = BuildProcessExecutionApp(CreateRejectingJobService(outcome));
        var executeEndpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(ep => ep.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName == "OgcProcessExecute");

        var context = BuildExecutionContext(app.Services);
        await executeEndpoint.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(expectedStatus);
        context.Response.Headers.RetryAfter.ToString().Should().Be("23");
        var responseText = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        responseText.Should().Contain(expectedTitle);
    }

    private static IGeoprocessingJobService CreateRejectingJobService(ExecutionAdmissionOutcome outcome)
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.EnsureCallerAuthorizedAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorResourceType>(),
                Arg.Any<OperatorOperation>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        jobService.SubmitProtocolJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IProcessCatalog>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<ExecutionJobRecord>>(_ => throw new GeoprocessingAdmissionException(
                outcome,
                ExecutionAdmissionDimension.Rate,
                policyRef: "test-policy",
                reason: "Admission rejected.",
                retryAfterSeconds: 23));
        return jobService;
    }

    private static WebApplication BuildProcessExecutionApp(IGeoprocessingJobService jobService)
    {
        var catalog = Substitute.For<IOgcProcessesCatalog>();
        var canonical = new BuiltInProcessCatalog();
        catalog.CanonicalCatalog.Returns(canonical);
        catalog.GetProcess(Arg.Any<string>()).Returns(call => canonical.GetProcess(call.Arg<string>()));
        catalog.ListProcesses().Returns(_ => canonical.ListProcesses());

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddLogging();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton(catalog);
        builder.Services.AddSingleton(jobService);
        builder.Services.AddSingleton(Substitute.For<IGeometryService>());
        builder.Services.AddSingleton(Substitute.For<IGeoprocessingJobTerminalService>());
        var app = builder.Build();
        app.MapOgcProcessesProcessEndpoints();
        return app;
    }

    private static DefaultHttpContext BuildExecutionContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            Response = { Body = new MemoryStream() },
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/ogc/processes/processes/honua-geoprocessing/execution";
        context.Request.RouteValues["processId"] = "honua-geoprocessing";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(BufferExecutionBody));
        return context;
    }
}
