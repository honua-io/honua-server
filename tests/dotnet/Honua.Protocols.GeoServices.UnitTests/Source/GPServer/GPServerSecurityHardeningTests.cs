// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

[Trait("Tier", "Fast")]
public sealed class GPServerSecurityHardeningTests
{
    [UnitTest]
    public void MapGPServerEndpoints_AllPostRoutes_CarryHandlerAuthorizedEndpointMetadata()
    {
        var builder = WebApplication.CreateBuilder();
        var app = builder.Build();
        app.MapGPServerEndpoints();

        var postRoutes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(ep => ep.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(HttpMethods.Post) == true)
            .Where(ep => ep.RoutePattern.RawText?.Contains("/GPServer", StringComparison.Ordinal) == true)
            .Where(ep => ep.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName is
                "GPServerServiceInfoPost" or
                "GPServerTaskInfoPost" or
                "GPServerSubmitJob" or
                "GPServerExecute" or
                "GPServerCancelJobPost")
            .ToArray();

        postRoutes.Should().HaveCount(5);
        foreach (var route in postRoutes)
        {
            route.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>()
                .Should().NotBeNull($"POST route '{route.DisplayName}' must enforce pre-auth form cap");
        }
    }

    [Theory]
    [InlineData("FindRoutes")]
    [InlineData("GenerateServiceAreas")]
    [InlineData("GetTravelModes")]
    [InlineData("GetToolInfo")]
    public async Task RoutingUtilityTasks_NonRoutingServiceId_EnforcesValidateServiceAsync(string taskName)
    {
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async("private-service", "GPServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.NotFound<MetadataV2Service>("Service not found."));
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities { SupportsRoute = true, SupportsServiceArea = true });

        var context = BuildHttpContext("private-service", taskName, new ServiceValidationDeps(validator, routing));
        var result = await GPServerEndpoints.HandleTaskInfo(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        await validator.Received(1).ValidateServiceV2Async("private-service", "GPServer", Arg.Any<CancellationToken>());
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().Contain("\"code\":404");
        await routing.DidNotReceiveWithAnyArgs().GetCapabilitiesAsync(default);
    }

    [Theory]
    [InlineData("FindRoutes", "service-area-only")]
    [InlineData("GenerateServiceAreas", "route-only")]
    [InlineData("GetTravelModes", "none")]
    [InlineData("GetToolInfo", "none")]
    public async Task RoutingUtilityTasks_NonRoutingServiceId_EnforcesProviderCapabilities(
        string taskName,
        string capabilityProfile)
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "public-svc", Name = "public-svc" },
            EnabledProtocols = ["GPServer"],
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        };
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async("public-svc", "GPServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service));
        var routing = Substitute.For<IRoutingProvider>();
        routing.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(CreateCapabilities(capabilityProfile));

        var context = BuildHttpContext("public-svc", taskName, new ServiceValidationDeps(validator, routing));
        var result = await GPServerEndpoints.HandleTaskInfo(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        await validator.Received(1).ValidateServiceV2Async("public-svc", "GPServer", Arg.Any<CancellationToken>());
        await routing.Received(1).GetCapabilitiesAsync(Arg.Any<CancellationToken>());
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().Contain("not supported by the configured routing provider");
    }

    [UnitTest]
    public async Task MapExceptionToResult_ThrottledAdmission_Returns429WithRetryAfter()
    {
        var context = BuildMinimalContext();
        var ex = new GeoprocessingAdmissionException(
            ExecutionAdmissionOutcome.Throttled,
            ExecutionAdmissionDimension.Rate,
            policyRef: "rate-limit",
            reason: "Rate limit exceeded.",
            retryAfterSeconds: 17);

        var result = GPServerEndpoints.MapExceptionToResult(context, NullLogger.Instance, "SubmitJob", ex);
        await result.ExecuteAsync(context);

        context.Response.Headers.RetryAfter.ToString().Should().Be("17");
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().Contain("429");
    }

    [UnitTest]
    public async Task MapExceptionToResult_DeniedAdmission_Returns503WithRetryAfter()
    {
        var context = BuildMinimalContext();
        var ex = new GeoprocessingAdmissionException(
            ExecutionAdmissionOutcome.Denied,
            ExecutionAdmissionDimension.Concurrency,
            policyRef: "concurrency",
            reason: "Concurrency limit reached.",
            retryAfterSeconds: 30);

        var result = GPServerEndpoints.MapExceptionToResult(context, NullLogger.Instance, "SubmitJob", ex);
        await result.ExecuteAsync(context);

        context.Response.Headers.RetryAfter.ToString().Should().Be("30");
        var body = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        body.Should().Contain("503");
    }

    [UnitTest]
    public async Task MapExceptionToResult_RequestAbortedCancellation_Returns499()
    {
        using var abortedCts = new CancellationTokenSource();
        abortedCts.Cancel();
        var context = BuildMinimalContext(abortedCts.Token);
        var ex = new OperationCanceledException("internal cancellation detail");

        var result = GPServerEndpoints.MapExceptionToResult(context, NullLogger.Instance, "Execute", ex);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(499);
    }

    [UnitTest]
    public async Task MapExceptionToResult_NonAbortCancellationAndTimeout_UsesStaticTimeoutMessage()
    {
        var cancelContext = BuildMinimalContext();
        var cancelEx = new OperationCanceledException("secret internal token message");
        var cancelResult = GPServerEndpoints.MapExceptionToResult(cancelContext, NullLogger.Instance, "Execute", cancelEx);
        await cancelResult.ExecuteAsync(cancelContext);

        var cancelBody = Encoding.UTF8.GetString(((MemoryStream)cancelContext.Response.Body).ToArray());
        cancelBody.Should().Contain("The request timed out.");
        cancelBody.Should().NotContain("secret internal token message");

        var timeoutContext = BuildMinimalContext();
        var timeoutEx = new TimeoutException("internal socket timeout details");
        var timeoutResult = GPServerEndpoints.MapExceptionToResult(timeoutContext, NullLogger.Instance, "Execute", timeoutEx);
        await timeoutResult.ExecuteAsync(timeoutContext);

        var timeoutBody = Encoding.UTF8.GetString(((MemoryStream)timeoutContext.Response.Body).ToArray());
        timeoutBody.Should().Contain("The request timed out.");
        timeoutBody.Should().NotContain("internal socket timeout details");
    }

    private static RoutingProviderCapabilities CreateCapabilities(string profile)
        => profile switch
        {
            "route-only" => new RoutingProviderCapabilities { SupportsRoute = true, SupportsServiceArea = false },
            "service-area-only" => new RoutingProviderCapabilities { SupportsRoute = false, SupportsServiceArea = true },
            _ => new RoutingProviderCapabilities { SupportsRoute = false, SupportsServiceArea = false },
        };

    private static DefaultHttpContext BuildHttpContext(
        string serviceId,
        string taskName,
        ServiceValidationDeps deps)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton(deps.Validator);
        services.AddSingleton(deps.Routing);

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() },
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = $"/rest/services/{serviceId}/GPServer/{taskName}";
        context.Request.QueryString = new QueryString("?f=json");
        context.Request.RouteValues["serviceId"] = serviceId;
        context.Request.RouteValues["taskName"] = taskName;
        return context;
    }

    private static DefaultHttpContext BuildMinimalContext(CancellationToken requestAborted = default)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            RequestAborted = requestAborted,
            Response = { Body = new MemoryStream() },
        };
        context.Request.Path = "/rest/services/test/GPServer/Buffer/execute";
        context.Request.QueryString = new QueryString("?f=json");
        return context;
    }

    private sealed record ServiceValidationDeps(IResourceValidator Validator, IRoutingProvider Routing);
}
