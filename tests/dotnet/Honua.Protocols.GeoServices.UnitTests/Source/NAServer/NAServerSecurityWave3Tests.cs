// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.NAServer;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.GeoServices.UnitTests.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerSecurityWave3Tests
{
    // --- ROUTE-1: Full matrix pair budget ignoring targetCount truncation ---

    [UnitTest]
    [Operation(Operations.ClosestFacility)]
    public void Route1_BuildClosestFacilitySolveRequest_1000x1000WithTargetCount1_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = DelimitedPoints(1000),
            ["facilities"] = DelimitedPoints(1000),
            ["defaultTargetFacilityCount"] = "1",
        };

        var act = () => NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxSolvePairs}*");
    }

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void Route1_BuildOdCostMatrixSolveRequest_1000x1000WithDestinationCount1_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["origins"] = DelimitedPoints(1000),
            ["destinations"] = DelimitedPoints(1000),
            ["defaultTargetDestinationCount"] = "1",
        };

        var act = () => NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxSolvePairs}*");
    }

    // --- ROUTE-2: ServiceArea pair budget, finite breaks, and break ceiling ---

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void Route2_BuildServiceAreaSolveRequest_FacilitiesTimesBreaksAboveBudget_Throws()
    {
        var configuration = new RoutingConfiguration();
        var caps = NAServerInputCaps.FromConfiguration(configuration);
        var breaks = string.Join(",", Enumerable.Range(1, 50));
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = DelimitedPoints(201),
            ["defaultBreaks"] = breaks,
        };

        var act = () => NAServerParameterTranslation.BuildServiceAreaSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage($"*maximum of {configuration.MaxSolvePairs}*");
    }

    [UnitTheory]
    [Operation(Operations.ServiceArea)]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("NaN")]
    [InlineData("1000000000")]
    [InlineData("61")]
    public void Route2_BuildServiceAreaSolveRequest_NonFiniteOrExcessiveBreak_Throws(string breakValue)
    {
        var caps = NAServerInputCaps.FromConfiguration(new RoutingConfiguration { MaxTravelTimeAreaMinutes = 60 });
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "0,0",
            ["defaultBreaks"] = breakValue,
        };

        var act = () => NAServerParameterTranslation.BuildServiceAreaSolveRequest(parameters, caps);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>();
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public void Route2_NAServerMetadata_AdvertisesServiceAreaBreakCeilings()
    {
        var configuration = new RoutingConfiguration
        {
            MaxTravelTimeAreaMinutes = 45,
            MaxTravelTimeAreaMeters = 25_000,
        };
        var document = NAServerMetadata.BuildGetToolInfoResult(
            "asyncServiceArea",
            "GenerateServiceAreas",
            new RoutingProviderCapabilities(SupportsServiceArea: true),
            configuration);
        var limits = document["results"]![0]!["value"]!["serviceLimits"]!;

        limits["maximumBreakTimeValue"]!.GetValue<double>().Should().Be(45d);
        limits["maximumBreakDistanceValue"]!.GetValue<double>().Should().Be(25_000d);
    }

    // --- ROUTE-3: Barrier vertex/ring caps wired from LimitsOptions ---

    [UnitTest]
    [Operation(Operations.Directions)]
    public void Route3_ParseBarriers_RejectsExcessiveVerticesRingsAndNonFiniteOrdinates()
    {
        var limits = new LimitsOptions { Geometry = new GeometryLimits { MaxVerticesPerGeometry = 10 } };
        var caps = NAServerInputCaps.FromConfiguration(new RoutingConfiguration(), limits);

        var denseRing = BuildGeoServicesPolygonJson(vertexCount: 15, ringCount: 1);
        var denseAct = () => NAServerParameterTranslation.ParseBarriers(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["polygonBarriers"] = denseRing },
            caps);
        denseAct.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*vertex count exceeds*");

        var tightCaps = caps with { MaxPartsPerBarrier = 2, MaxVerticesPerBarrier = 100, MaxTotalBarrierVertices = 100 };
        var manyRings = BuildGeoServicesPolygonJson(vertexCount: 4, ringCount: 3);
        var ringsAct = () => NAServerParameterTranslation.ParseBarriers(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["polygonBarriers"] = manyRings },
            tightCaps);
        ringsAct.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*part/ring count exceeds*");

        var cumulativeCaps = caps with { MaxVerticesPerBarrier = 10, MaxTotalBarrierVertices = 12 };
        var twoPolygons = """{"features":[{"geometry":{"rings":[[[0,0],[1,0],[1,1],[0,1],[0,2],[1,2],[0,0]]]}},{"geometry":{"rings":[[[0,0],[1,0],[1,1],[0,1],[0,2],[1,2],[0,0]]]}}]}""";
        var cumulativeAct = () => NAServerParameterTranslation.ParseBarriers(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["polygonBarriers"] = twoPolygons },
            cumulativeCaps);
        cumulativeAct.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*total barrier vertex count exceeds*");
    }

    // --- ROUTE-4: Web tools map RoutingSolveCapacityExceededException -> 503 with Retry-After ---

    [UnitTest]
    [Operation(Operations.Directions)]
    public async Task Route4_FindRoutesWebTool_CapacityExceeded_Returns503WithRetryAfter()
    {
        var provider = Substitute.For<IRoutingProvider>();
        provider.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsRoute: true));
        provider.SolveRouteAsync(Arg.Any<RouteSolveRequest>(), Arg.Any<CancellationToken>())
            .Returns<RouteSolveResult>(_ => throw new RoutingSolveCapacityExceededException(
                RoutingSolveCapacityLimiter.CapacityExceededMessage));

        using var serviceProvider = BuildServices(provider);
        using var body = new MemoryStream();
        var context = CreateHttpContext(serviceProvider, body, "/rest/services/Routing/NAServer/FindRoutes/execute");
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Stops"] = "-122.4,37.7;-122.5,37.8",
            ["f"] = "json",
        };

        var result = await FindRoutesWebTool.ExecuteAsync(context, CancellationToken.None, () => parameters);
        await result.ExecuteAsync(context);

        AssertGeoServicesCapacityUnavailable(context, body);
    }

    [UnitTest]
    [Operation(Operations.ServiceArea)]
    public async Task Route4_GenerateServiceAreasWebTool_CapacityExceeded_Returns503WithRetryAfter()
    {
        var provider = Substitute.For<IRoutingProvider>();
        provider.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new RoutingProviderCapabilities(SupportsServiceArea: true));
        provider.SolveServiceAreaAsync(Arg.Any<ServiceAreaSolveRequest>(), Arg.Any<CancellationToken>())
            .Returns<ServiceAreaSolveResult>(_ => throw new RoutingSolveCapacityExceededException(
                RoutingSolveCapacityLimiter.CapacityExceededMessage));

        using var serviceProvider = BuildServices(provider);
        using var body = new MemoryStream();
        var context = CreateHttpContext(serviceProvider, body, "/rest/services/Routing/NAServer/GenerateServiceAreas/execute");
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Facilities"] = "-122.4,37.7",
            ["Break_Values"] = "5 10",
            ["f"] = "json",
        };

        var result = await GenerateServiceAreasWebTool.ExecuteAsync(context, CancellationToken.None, () => parameters);
        await result.ExecuteAsync(context);

        AssertGeoServicesCapacityUnavailable(context, body);
    }

    private static void AssertGeoServicesCapacityUnavailable(HttpContext context, MemoryStream body)
    {
        context.Response.Headers.RetryAfter.ToString().Should().Be(
            RoutingSolveCapacityLimiter.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture));
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");

        body.Position = 0;
        using var document = JsonDocument.Parse(body);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable);
        error.GetProperty("retryable").GetBoolean().Should().BeTrue();
        error.GetProperty("retryAfterSeconds").GetInt32().Should().Be(RoutingSolveCapacityLimiter.RetryAfterSeconds);
    }

    private static ServiceProvider BuildServices(IRoutingProvider provider)
    {
        var services = new ServiceCollection();
        services.AddSingleton(provider);
        services.AddSingleton<IOptions<RoutingConfiguration>>(Options.Create(new RoutingConfiguration()));
        services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateHttpContext(IServiceProvider serviceProvider, Stream body, string path)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = serviceProvider,
        };
        context.Request.Path = path;
        context.Response.Body = body;
        return context;
    }

    private static string DelimitedPoints(int count)
        => string.Join(';', Enumerable.Range(0, count).Select(i => string.Create(CultureInfo.InvariantCulture, $"{i * 0.001},0")));

    private static string BuildGeoServicesPolygonJson(int vertexCount, int ringCount)
    {
        var sb = new StringBuilder("{\"rings\":[");
        for (var r = 0; r < ringCount; r++)
        {
            if (r > 0)
            {
                sb.Append(',');
            }

            sb.Append('[');
            for (var v = 0; v < vertexCount; v++)
            {
                if (v > 0)
                {
                    sb.Append(',');
                }

                sb.Append('[').Append(v.ToString(CultureInfo.InvariantCulture)).Append(',').Append(r.ToString(CultureInfo.InvariantCulture)).Append(']');
            }

            sb.Append(']');
        }

        sb.Append("]}");
        return sb.ToString();
    }
}
