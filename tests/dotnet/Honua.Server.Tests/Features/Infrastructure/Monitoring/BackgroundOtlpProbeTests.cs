// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class BackgroundOtlpProbeTests
{
    [UnitTheory]
    [InlineData(HttpProtocols.Http2, null)]
    [InlineData(HttpProtocols.Http2, "grpc")]
    [InlineData(HttpProtocols.Http1, "http/protobuf")]
    public async Task Probe_CollectorAcceptsOnlyTheExportersProtocol_IsHealthy(HttpProtocols collector, string? exporterProtocol)
    {
        var snapshot = await ProbeAsync(collector, exporterProtocol);

        snapshot.State.Should().Be(OtlpProbeState.Healthy, snapshot.LastError);
    }

    [UnitTest]
    public async Task Probe_CollectorDoesNotAcceptTheExportersProtocol_IsUnreachable()
    {
        var snapshot = await ProbeAsync(HttpProtocols.Http1, exporterProtocol: "grpc");

        snapshot.State.Should().Be(OtlpProbeState.Unreachable);
    }

    private static async Task<OtlpProbeSnapshot> ProbeAsync(HttpProtocols collectorProtocol, string? exporterProtocol)
    {
        await using var collector = await StartCollectorAsync(collectorProtocol);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = collector.Urls.Single(),
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = exporterProtocol,
        }).Build();
        var clients = Substitute.For<IHttpClientFactory>();
        clients.CreateClient(BackgroundOtlpProbe.HttpClientName).Returns(_ => new HttpClient(new HttpClientHandler()));
        using var probe = new BackgroundOtlpProbe(
            new OtlpProbeDependencies
            {
                TracingOptions = Options.Create(new TracingOptions()),
                Configuration = configuration,
                HttpClientFactory = clients,
            },
            interval: TimeSpan.FromMilliseconds(20));

        await probe.StartAsync(CancellationToken.None);
        var elapsed = Stopwatch.StartNew();
        while (probe.Snapshot.State == OtlpProbeState.Unknown && elapsed.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(20);
        }

        await probe.StopAsync(CancellationToken.None);
        return probe.Snapshot;
    }

    private static async Task<WebApplication> StartCollectorAsync(HttpProtocols protocol)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(System.Net.IPAddress.Loopback, 0, listener => listener.Protocols = protocol));
        var collector = builder.Build();
        collector.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return Task.CompletedTask;
        });
        await collector.StartAsync();
        return collector;
    }
}
