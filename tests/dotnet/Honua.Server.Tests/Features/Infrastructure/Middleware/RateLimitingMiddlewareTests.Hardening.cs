// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Core.Features.RateLimiting.Domain;
using Honua.Infrastructure.RateLimiting;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Middleware;

public sealed partial class RateLimitingMiddlewareTests
{
    [UnitTheory]
    [InlineData("/healthz")]
    [InlineData("/healthz/live")]
    [InlineData("/healthz/ready")]
    [InlineData("/healthz/startup")]
    public async Task InvokeAsync_HealthzProbes_AreExemptFromRateLimiting(string probePath)
    {
        var middleware = CreateMiddleware(limit: 1);

        for (var i = 0; i < 5; i++)
        {
            var context = CreateContext("198.51.100.240");
            context.Request.Path = probePath;
            await middleware.InvokeAsync(context);
            context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        }
    }

    [UnitTest]
    public async Task InvokeAsync_WithNullRemoteIpAddress_StillRateLimitsAuthenticatedAndAnonymousCallers()
    {
        var middleware = CreateMiddleware(limit: 1);

        var authFirst = CreateContext(remoteIp: null, subject: "uds-user-" + Guid.NewGuid().ToString("N"));
        await middleware.InvokeAsync(authFirst);
        var authSecond = CreateContext(remoteIp: null, subject: authFirst.User.FindFirst("sub")!.Value);
        await middleware.InvokeAsync(authSecond);

        authFirst.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        authSecond.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);

        var anonTenant = "uds-anon-" + Guid.NewGuid().ToString("N");
        var anonFirst = CreateContext(remoteIp: null, tenantId: anonTenant);
        await middleware.InvokeAsync(anonFirst);
        var anonSecond = CreateContext(remoteIp: null, tenantId: anonTenant);
        await middleware.InvokeAsync(anonSecond);

        anonFirst.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        anonSecond.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    [UnitTest]
    public async Task InvokeAsync_CategoryCeilings_EnforceConfiguredUploadQueryAndMetadataLimits()
    {
        var nextCalls = 0;
        var middleware = CreateIsolatedMiddleware(
            new RateLimitingOptions
            {
                Enabled = true,
                GlobalRequestsPerMinute = 1000,
                UploadRequestsPerMinute = 1,
                QueryRequestsPerMinute = 2,
                MetadataRequestsPerMinute = 1,
            },
            () => nextCalls++);

        (await InvokeCategoryRequestAsync(middleware, "POST", "/api/v1/admin/import/upload")).Should().Be(StatusCodes.Status200OK);
        (await InvokeCategoryRequestAsync(middleware, "POST", "/api/v1/admin/import/upload")).Should().Be(StatusCodes.Status429TooManyRequests);

        (await InvokeCategoryRequestAsync(middleware, "GET", "/openapi.json")).Should().Be(StatusCodes.Status200OK);
        (await InvokeCategoryRequestAsync(middleware, "GET", "/openapi.json")).Should().Be(StatusCodes.Status429TooManyRequests);

        (await InvokeCategoryRequestAsync(middleware, "GET", "/ogc/collections/demo/items")).Should().Be(StatusCodes.Status200OK);
        (await InvokeCategoryRequestAsync(middleware, "GET", "/rest/services/demo/FeatureServer/0/query")).Should().Be(StatusCodes.Status200OK);
        (await InvokeCategoryRequestAsync(middleware, "GET", "/ogc/collections/demo/items")).Should().Be(StatusCodes.Status429TooManyRequests);
        nextCalls.Should().Be(4);
    }

    [UnitTest]
    public async Task InvokeAsync_SharedStoreFailure_Returns503AndLogsRefusalNotAllowing()
    {
        var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=test;Username=test");
        await dataSource.DisposeAsync();
        var store = new PostgresRateLimitCounterStore(new JobStoreDatabase(dataSource));
        using var logCapture = new ErrorLogCapture();
        var middleware = new RateLimitingMiddleware(
            next: context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            new RateLimitingDependencies
            {
                PolicyStore = Substitute.For<IRateLimitPolicyStore>(),
                Options = Options.Create(new RateLimitingOptions { Enabled = true, GlobalRequestsPerMinute = 10 }),
                Logger = logCapture.CreateLogger<RateLimitingMiddleware>(),
                TimeProvider = new FrozenTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 10, TimeSpan.Zero)),
                PostgresCounterStore = store,
            });

        var context = CreateContext("198.51.100.162");
        await middleware.InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        logCapture.Diagnostics.Should().NotBeNullOrWhiteSpace();
        logCapture.Diagnostics.Should().NotContainEquivalentOf("allowing request");
        logCapture.Diagnostics.Should().Contain("503");
    }

    [UnitTheory]
    [InlineData("RateLimiting:General:GlobalRequestsPerMinute", "0")]
    [InlineData("RateLimiting:Throttles:PasswordSignInPerMinute", "0")]
    public async Task AddRateLimiting_InvalidOptions_FailsAtHostStartup(string key, string value)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [key] = value,
        });
        builder.Services.AddRateLimiting(builder.Configuration);
        using var host = builder.Build();

        var act = () => host.StartAsync();

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    [UnitTheory]
    [InlineData("QueryRequestsPerMinute", 100001)]
    [InlineData("UploadRequestsPerMinute", 10001)]
    [InlineData("MetadataRequestsPerMinute", 100001)]
    public void RateLimitingOptionsValidator_AboveUpperBound_FailsValidation(string propertyName, int value)
    {
        var options = new RateLimitingOptions();
        typeof(RateLimitingOptions).GetProperty(propertyName)!.SetValue(options, value);
        var validator = new RateLimitingOptionsValidator();

        var result = validator.Validate(name: null, options);

        result.Failed.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("GET", "/ogc/services/demo/wms?service=WMS&request=GetMap")]
    [InlineData("GET", "/ogc/services/demo/wms/?service=WMS&request=GetMap")]
    [InlineData("GET", "/ogc/services/demo/wcs?service=WCS&request=GetCoverage")]
    [InlineData("GET", "/ogc/services/demo/wcs/?service=WCS&request=GetCoverage")]
    [InlineData("GET", "/ogc/wms?service=WMS&request=GetMap")]
    [InlineData("GET", "/ogc/wcs/demo?service=WCS&request=GetCoverage")]
    [InlineData("GET", "/rest/services/demo/MapServer/WMS?service=WMS&request=GetMap")]
    [InlineData("GET", "/rest/services/demo/ImageServer/WCS?service=WCS&request=GetCoverage")]
    [InlineData("GET", "/rest/services/demo/ImageServer/exportImage")]
    [InlineData("POST", "/wfs?request=GetCapabilities")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryTopFeatures")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryDateBins")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryBins")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryH3")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryClusters")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/spatialJoin")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryBufferAggregate")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryDensity")]
    [InlineData("GET", "/rest/services/demo/FeatureServer/0/queryRelatedRecords")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryRelatedRecords")]
    [InlineData("POST", "/rest/services/demo/MapServer/0/queryRelatedRecords")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/queryAttachments")]
    [InlineData("POST", "/rest/services/demo/FeatureServer/0/generateRenderer")]
    [InlineData("POST", "/rest/services/demo/MapServer/generateRenderer")]
    [InlineData("GET", "/rest/services/demo/MapServer/exportTiles")]
    [InlineData("POST", "/rest/services/demo/ImageServer/exportTiles")]
    [InlineData("GET", "/rest/services/demo/MapServer/generateKml")]
    [InlineData("GET", "/rest/services/demo/ImageServer/kml/image.kmz")]
    [InlineData("POST", "/rest/services/demo/ImageServer/getSamples")]
    [InlineData("POST", "/rest/services/demo/ImageServer/calculateVolume")]
    [InlineData("POST", "/rest/services/demo/ImageServer/computeStatisticsHistograms")]
    [InlineData("POST", "/rest/services/demo/ImageServer/computeClassStatistics")]
    [InlineData("POST", "/rest/services/demo/ImageServer/computeHistograms")]
    [InlineData("POST", "/ogc/features/collections/demo/clusters")]
    [InlineData("POST", "/ogc/features/collections/demo/spatial-join")]
    [InlineData("POST", "/ogc/features/collections/demo/buffer-aggregate")]
    [InlineData("POST", "/ogc/features/collections/demo/density")]
    public async Task InvokeAsync_OgcWmsWcsAndExtendedComputeRoutes_EnforceQueryCategoryLimit(
        string method, string pathAndQuery)
        => await AssertCategoryLimitAppliesAsync(
            new RateLimitingOptions
            {
                Enabled = true,
                GlobalRequestsPerMinute = 1000,
                MetadataRequestsPerMinute = 100,
                QueryRequestsPerMinute = 1,
            },
            (method, pathAndQuery),
            "QueryRequestsPerMinute");

    [UnitTheory]
    [InlineData("/ogc/services/demo/wms?service=WMS&request=GetCapabilities")]
    [InlineData("/ogc/services/demo/wms/?service=WMS&request=GetCapabilities")]
    [InlineData("/ogc/services/demo/wcs?service=WCS&request=GetCapabilities")]
    [InlineData("/ogc/services/demo/wcs/?service=WCS&request=GetCapabilities")]
    [InlineData("/ogc/wms?service=WMS&request=GetCapabilities")]
    [InlineData("/ogc/wcs/demo?service=WCS&request=GetCapabilities")]
    [InlineData("/rest/services/demo/MapServer/WMS?service=WMS&request=GetCapabilities")]
    [InlineData("/rest/services/demo/ImageServer/WCS?service=WCS&request=GetCapabilities")]
    public async Task InvokeAsync_OgcGetCapabilities_EnforcesMetadataCategoryLimit(string pathAndQuery)
        => await AssertMetadataLimitAppliesAsync(pathAndQuery);

    [UnitTest]
    public async Task InvokeAsync_ServiceDescriptionWithOperationLikeName_EnforcesMetadataCategoryLimit()
        => await AssertMetadataLimitAppliesAsync("/rest/services/find-parks/MapServer");

    private static Task AssertMetadataLimitAppliesAsync(string pathAndQuery)
        => AssertCategoryLimitAppliesAsync(
            new RateLimitingOptions
            {
                Enabled = true,
                GlobalRequestsPerMinute = 1000,
                MetadataRequestsPerMinute = 1,
                QueryRequestsPerMinute = 100,
            },
            ("GET", pathAndQuery),
            "MetadataRequestsPerMinute");

    private static async Task AssertCategoryLimitAppliesAsync(
        RateLimitingOptions options,
        (string Method, string PathAndQuery) request,
        string expectedSetting)
    {
        var nextCalls = 0;
        var middleware = CreateIsolatedMiddleware(options, onNext: () => nextCalls++);

        var first = await InvokeCategoryContextAsync(middleware, request.Method, request.PathAndQuery);
        var second = await InvokeCategoryContextAsync(middleware, request.Method, request.PathAndQuery);

        first.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        nextCalls.Should().Be(1);
        second.Response.Headers.Should().ContainKey("Retry-After");
        second.Response.Headers["X-RateLimit-Limit"].ToString().Should().Be("1");
        second.Response.Headers["X-RateLimit-Remaining"].ToString().Should().Be("0");
        second.Response.Body.Position = 0;
        using var reader = new StreamReader(second.Response.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        body.Should().Contain(expectedSetting);
    }

    [UnitTest]
    public async Task InvokeAsync_TileWithOperationLikeServiceName_DoesNotConsumeQueryBudget()
    {
        var nextCalls = 0;
        var middleware = CreateIsolatedMiddleware(
            new RateLimitingOptions
            {
                Enabled = true,
                GlobalRequestsPerMinute = 1000,
                MetadataRequestsPerMinute = 1,
                QueryRequestsPerMinute = 1,
            },
            onNext: () => nextCalls++);

        var first = await InvokeCategoryContextAsync(middleware, "GET", "/rest/services/ExportZones/MapServer/tile/3/2/1");
        var second = await InvokeCategoryContextAsync(middleware, "GET", "/rest/services/ExportZones/MapServer/tile/3/2/1");

        first.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        second.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        nextCalls.Should().Be(2);
    }

    private static RateLimitingMiddleware CreateIsolatedMiddleware(RateLimitingOptions options, Action? onNext = null)
        => new(
            next: context =>
            {
                onNext?.Invoke();
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            new RateLimitingDependencies
            {
                PolicyStore = Substitute.For<IRateLimitPolicyStore>(),
                Options = Options.Create(options),
                Logger = NullLogger<RateLimitingMiddleware>.Instance,
                TimeProvider = new FrozenTimeProvider(new DateTimeOffset(2026, 11, 24, 12, 0, 10, TimeSpan.Zero)),
                CounterStore = new ShardedRateLimitCounterStore(1024),
            });

    private static async Task<int> InvokeCategoryRequestAsync(RateLimitingMiddleware middleware, string method, string path)
        => (await InvokeCategoryContextAsync(middleware, method, path)).Response.StatusCode;

    private static async Task<HttpContext> InvokeCategoryContextAsync(
        RateLimitingMiddleware middleware, string method, string pathAndQuery)
    {
        var context = CreateContext("198.51.100.161", httpMethod: method);
        var queryStart = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        if (queryStart >= 0)
        {
            context.Request.Path = pathAndQuery[..queryStart];
            context.Request.QueryString = new QueryString(pathAndQuery[queryStart..]);
        }
        else
        {
            context.Request.Path = pathAndQuery;
        }

        await middleware.InvokeAsync(context);
        return context;
    }

    private sealed class FrozenTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
