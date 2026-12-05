// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Server.Features.HealthCheck;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.HealthCheck;

[Protocol(TestProtocols.TestQuality)]
public sealed class RasterGdalDriversHealthCheckTests
{
    [UnitTest]
    public async Task CheckHealthAsync_WithDisabledDrivers_DegradesAndNamesThem()
    {
        var availability = Substitute.For<IRasterStorageAvailability>();
        availability.IsInstalledAsync(Arg.Any<CancellationToken>()).Returns(true);
        availability.FindDisabledGdalDriversAsync(Arg.Any<CancellationToken>()).Returns(["GTiff", "PNG", "JPEG"]);

        var result = await new RasterGdalDriversHealthCheck(availability).CheckHealthAsync(DegradedContext());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("GTiff, PNG, JPEG").And.Contain("postgis.gdal_enabled_drivers");
        result.Data[RasterGdalDriversHealthCheck.DisabledDriversDataKey].Should().BeEquivalentTo(new[] { "GTiff", "PNG", "JPEG" });
    }

    [UnitTest]
    public async Task CheckHealthAsync_WithoutRasterStorage_IsHealthyWithoutProbingDrivers()
    {
        var availability = Substitute.For<IRasterStorageAvailability>();
        availability.IsInstalledAsync(Arg.Any<CancellationToken>()).Returns(false);

        var result = await new RasterGdalDriversHealthCheck(availability).CheckHealthAsync(DegradedContext());

        result.Status.Should().Be(HealthStatus.Healthy);
        await availability.DidNotReceive().FindDisabledGdalDriversAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CheckHealthAsync_WithEveryDriverEnabled_IsHealthy()
    {
        var availability = Substitute.For<IRasterStorageAvailability>();
        availability.IsInstalledAsync(Arg.Any<CancellationToken>()).Returns(true);
        availability.FindDisabledGdalDriversAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<string>());

        var result = await new RasterGdalDriversHealthCheck(availability).CheckHealthAsync(DegradedContext());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    private static HealthCheckContext DegradedContext() => new()
    {
        Registration = new HealthCheckRegistration(
            RasterGdalDriversHealthCheck.CheckName,
            Substitute.For<IHealthCheck>(),
            HealthStatus.Degraded,
            tags: null),
    };
}
