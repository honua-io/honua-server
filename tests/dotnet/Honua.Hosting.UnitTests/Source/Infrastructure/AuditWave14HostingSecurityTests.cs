// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Hosting.UnitTests.Source.Infrastructure;

public sealed class AuditWave14HostingSecurityTests
{
    [UnitTest]
    public void CoordinateTransformer_AdjustExtentForScale_NonFiniteScaleReturnsOriginal()
    {
        var extent = new SkiaMapRenderer.RenderExtent(-10, -10, 10, 10);

        CoordinateTransformer.AdjustExtentForScale(extent, double.NaN, 256, 256, 96, 4326)
            .Should().Be(extent);
        CoordinateTransformer.AdjustExtentForScale(extent, double.PositiveInfinity, 256, 256, 96, 4326)
            .Should().Be(extent);
        CoordinateTransformer.AdjustExtentForScale(extent, double.NegativeInfinity, 256, 256, 96, 4326)
            .Should().Be(extent);
    }

    [UnitTest]
    public void CoordinateTransformer_AdjustExtentForScale_ExtremeGeographicExtentTerminatesAndClamps()
    {
        var extreme = new SkiaMapRenderer.RenderExtent(-1e20, -10, -1e20 + 10, 10);

        var result = CoordinateTransformer.AdjustExtentForScale(extreme, 50_000, 256, 256, 96, 4326);

        double.IsFinite(result.MinX).Should().BeTrue();
        double.IsFinite(result.MaxX).Should().BeTrue();
        result.MinX.Should().BeInRange(-180.0, 180.0);
        result.MaxX.Should().BeInRange(-180.0, 180.0);
    }

    [UnitTest]
    public void CoordinateTransformer_AdjustExtentForScale_InfiniteExtentCoordinatesDoNotHang()
    {
        var infinite = new SkiaMapRenderer.RenderExtent(double.NegativeInfinity, -10, 10, 10);

        var result = CoordinateTransformer.AdjustExtentForScale(infinite, 50_000, 256, 256, 96, 4326);

        result.Should().Be(infinite);
    }

    [UnitTest]
    public void ExpressionEvaluator_IndexOfAndSlice_ExtremeFloatIndicesClampWithoutOverflow()
    {
        var props = ImmutableDictionary<string, object?>.Empty;
        var zoom = RenderZoom.NotDerivable("test");

        var indexOfExpr = MapLibreExpressionParser.Parse("""["index-of", "a", "abc", 1e20]""");
        ExpressionEvaluator.Evaluate(indexOfExpr, props, zoom).Should().Be(-1d);

        var sliceStartExpr = MapLibreExpressionParser.Parse("""["slice", "abcdef", 1e20]""");
        ExpressionEvaluator.Evaluate(sliceStartExpr, props, zoom).Should().Be(string.Empty);

        var sliceEndExpr = MapLibreExpressionParser.Parse("""["slice", "abcdef", 1, 1e20]""");
        ExpressionEvaluator.Evaluate(sliceEndExpr, props, zoom).Should().Be("bcdef");

        var sliceNegExpr = MapLibreExpressionParser.Parse("""["slice", "abcdef", -1e20, 3]""");
        ExpressionEvaluator.Evaluate(sliceNegExpr, props, zoom).Should().Be("abc");
    }

    [UnitTest]
    public void StyleDocumentWithheldFields_WithoutWithheldDrawingInfo_MalformedJsonFailsClosed()
    {
        var withheld = new HashSet<string>(["secret_field"], StringComparer.OrdinalIgnoreCase);

        var result = StyleDocumentWithheldFields.WithoutWithheldDrawingInfo("not json secret_field", withheld);

        result.Should().Be("{}");
        result.Should().NotContain("secret_field");
    }

    [UnitTest]
    public void LegendImageComposer_Measure_OverflowingDimensionsThrow()
    {
        var entries = new[]
        {
            new LegendImageComposer.LegendImageEntry(
                new MapLibreStyleLayer { Id = "layer", Type = "fill" },
                new LegendClass("Label", ImmutableDictionary<string, object?>.Empty))
        };

        var act = () => LegendImageComposer.Measure(entries, int.MaxValue, 16);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public async Task AnonymousOnlyOutputCachePolicy_SecondaryAuthenticatedIdentityDisablesCaching()
    {
        var policy = new AnonymousOnlyOutputCachePolicy();
        var principal = new ClaimsPrincipal(
        [
            new ClaimsIdentity(),
            new ClaimsIdentity([new Claim(ClaimTypes.Name, "user")], "Bearer")
        ]);
        var httpContext = new DefaultHttpContext { User = principal };
        var cacheContext = new OutputCacheContext { HttpContext = httpContext, EnableOutputCaching = true };

        await policy.CacheRequestAsync(cacheContext, CancellationToken.None);
        cacheContext.EnableOutputCaching.Should().BeFalse();
        cacheContext.AllowCacheLookup.Should().BeFalse();
        cacheContext.AllowCacheStorage.Should().BeFalse();

        cacheContext.AllowCacheStorage = true;
        await policy.ServeResponseAsync(cacheContext, CancellationToken.None);
        cacheContext.AllowCacheStorage.Should().BeFalse();
    }

    [UnitTest]
    public void GeometryOutputProcessor_ApplyLimits_NonFiniteSimplifyToleranceIsIgnored()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 3857);
        var line = factory.CreateLineString(
        [
            new Coordinate(0, 0),
            new Coordinate(1, 5),
            new Coordinate(10, 0)
        ]);
        var limits = new GeometryLimits
        {
            SimplifyTolerance = double.NaN,
            MaxCoordinatePrecision = -1
        };

        var result = GeometryOutputProcessor.ApplyLimits(line, limits);

        result.Should().NotBeNull();
        result!.NumPoints.Should().Be(3);
    }

    [UnitTest]
    public async Task HostValidationMiddleware_WildcardRejectsBareLeadingDotHost()
    {
        var middleware = CreateHostValidationMiddleware("*.example.com");
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var badContext = new DefaultHttpContext { RequestServices = services };
        badContext.Request.Host = new HostString(".example.com");
        badContext.Request.Path = "/api/test";

        await middleware.InvokeAsync(badContext);
        badContext.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var goodContext = new DefaultHttpContext { RequestServices = services };
        goodContext.Request.Host = new HostString("api.example.com");
        goodContext.Request.Path = "/api/test";

        await middleware.InvokeAsync(goodContext);
        goodContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    private static HostValidationMiddleware CreateHostValidationMiddleware(string allowedHosts)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostValidation:Enabled"] = "true",
                ["AllowedHosts"] = allowedHosts
            })
            .Build();
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Production);
        return new HostValidationMiddleware(
            static context =>
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            configuration,
            env,
            NullLogger<HostValidationMiddleware>.Instance);
    }
}
