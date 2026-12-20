// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.StaticMap;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features;

public sealed class AuditWave21ServerFeaturesTests
{
    [UnitTest]
    public void BuildVectorFields_WithEnforcedMaskedFields_OmitsMaskedNames()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "res-1",
                Name = "parcels",
                Title = "Parcels",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "public_name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "ssn", Type = MetadataV2FieldType.String, Description = "Sensitive" },
                new MetadataV2Field { Name = "hidden_note", Type = MetadataV2FieldType.String, Hidden = true },
            ],
        };

        var method = typeof(TileOperationExecutionCore).GetMethod(
            "BuildVectorFields",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var args = method.GetParameters().Length == 2
            ? new object?[] { resource, ImmutableArray.Create("SSN") }
            : new object?[] { resource };
        var fields = (Dictionary<string, string>)method.Invoke(null, args)!;

        fields.Should().ContainKey("id");
        fields.Should().ContainKey("public_name");
        fields.Should().NotContainKey("ssn");
        fields.Should().NotContainKey("hidden_note");
    }

    [UnitTheory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(" ... ")]
    public void SanitizeKeySegment_DotSegments_ReturnsFallbackUnderscore(string segment)
    {
        var method = typeof(TileOperationExecutionCore).GetMethod(
            "SanitizeKeySegment",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var sanitized = (string)method.Invoke(null, [segment])!;

        sanitized.Should().Be("_");
    }

    [UnitTheory]
    [InlineData("rgb(NaN, 0, 0)")]
    [InlineData("rgb(Infinity, 0, 0)")]
    [InlineData("rgba(10, 20, 30, NaN)")]
    [InlineData("rgba(10, 20, 30, Infinity)")]
    [InlineData("hsl(120, NaN%, 50%)")]
    [InlineData("hsl(120, 50%, Infinity%)")]
    [InlineData("hsla(120, 50%, 50%, NaN)")]
    public void TryParseMapLibreColor_NonFiniteChannels_ReturnsFalse(string colorLiteral)
    {
        var parsed = StyleJsonUtilities.TryParseMapLibreColor(colorLiteral, out _);

        parsed.Should().BeFalse();
    }

    [UnitTest]
    public void ClampOpacity_NaN_ReturnsZero()
    {
        var clamped = StyleJsonUtilities.ClampOpacity(double.NaN);

        clamped.Should().Be(0d);
    }

    [UnitTheory]
    [InlineData("red:101|0,0|1,1")]
    [InlineData("#FF0000:1e30|0,0|1,1")]
    public void TryParsePath_StrokeWidthExceedsMax_ReturnsFalse(string pathSpec)
    {
        var parsed = StaticMapEndpoints.TryParsePath(pathSpec, maxVertices: 10, out var path, out var error);

        parsed.Should().BeFalse();
        path.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public async Task LayerStyleOutputCachePolicy_VariesByLayerIdRouteValue()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        OutputCachingRegistration.ConfigureOutputCaching(services, configuration);
        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<OutputCacheOptions>>().Value;

        var property = typeof(OutputCacheOptions).GetProperty(
            "NamedPolicies",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var policies = (IDictionary<string, IOutputCachePolicy>)property.GetValue(options)!;
        var layerStylePolicy = policies["LayerStyle"];
        var cacheContext = new OutputCacheContext { HttpContext = new DefaultHttpContext() };

        await layerStylePolicy.CacheRequestAsync(cacheContext, CancellationToken.None);

        cacheContext.CacheVaryByRules.RouteValueNames.Should().Contain("layerId");
        cacheContext.CacheVaryByRules.RouteValueNames.Should().NotContain("publicationId");
    }

    [UnitTest]
    public async Task GetComprehensiveHealth_ForwardsRequestAbortedCancellationToken()
    {
        var healthCheckService = Substitute.For<HealthCheckService>();
        CancellationToken observedToken = default;
        healthCheckService
            .CheckHealthAsync(Arg.Any<Func<HealthCheckRegistration, bool>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                observedToken = call.ArgAt<CancellationToken>(1);
                return new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero);
            });

        using var loggerFactory = LoggerFactory.Create(_ => { });
        using var cts = new CancellationTokenSource();
        var httpContext = new DefaultHttpContext { RequestAborted = cts.Token };
        var method = typeof(ProductionMonitoringEndpoints).GetMethod(
            "GetComprehensiveHealth",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var args = method.GetParameters().Length == 3
            ? new object?[] { httpContext, healthCheckService, loggerFactory }
            : new object?[] { healthCheckService, loggerFactory };

        await (Task<IResult>)method.Invoke(null, args)!;

        observedToken.Should().Be(cts.Token);
    }

    [UnitTest]
    public async Task TileOperationsHandleStartJob_UnexpectedArgumentException_DoesNotLeakMessage()
    {
        var secret = "internal-param-secret-name-98765";
        var jobService = Substitute.For<ITileCacheJobService>();
        jobService
            .SubmitAsync(Arg.Any<TileOperationSubmission>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new ArgumentException(secret));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<LimitsOptions>();
        await using var provider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = provider };
        httpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("role", "Admin")], "test"));
        httpContext.Request.Path = "/api/v1/admin/tile-operations/jobs";

        var method = typeof(TileOperationsEndpoints).GetMethod(
            "HandleStartJob",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var request = new TileOperationStartRequest { Operation = "invalidate" };
        var task = (Task)method.Invoke(null, [request, httpContext, jobService, CancellationToken.None])!;
        await task;
        var typedResult = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var innerResult = (IResult)typedResult.GetType().GetProperty("Result")!.GetValue(typedResult)!;
        var body = await ExecuteResultAsync(innerResult, provider);

        body.Should().NotContain(secret);
    }

    private static async Task<string> ExecuteResultAsync(IResult result, IServiceProvider provider)
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        await using var stream = new MemoryStream();
        context.Response.Body = stream;
        await result.ExecuteAsync(context);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
