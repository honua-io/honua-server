// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.Admin)]
public sealed class ComprehensiveHealthCancellationTests
{
    [UnitTest]
    [Operation(Operations.Performance)]
    [Endpoint("GET /monitoring/health/comprehensive")]
    public async Task GetComprehensiveHealth_CallerDisconnects_StopsTheChecksAndPropagates()
    {
        using var disconnected = new CancellationTokenSource();
        await disconnected.CancelAsync();
        var healthChecks = Substitute.For<HealthCheckService>();
        healthChecks.CheckHealthAsync(Arg.Any<Func<HealthCheckRegistration, bool>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.ArgAt<CancellationToken>(1).ThrowIfCancellationRequested();
                return new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero);
            });

        var check = () => ProductionMonitoringEndpoints.GetComprehensiveHealth(
            healthChecks, NullLoggerFactory.Instance, new DefaultHttpContext { RequestAborted = disconnected.Token });

        await check.Should().ThrowAsync<OperationCanceledException>();
    }
}
