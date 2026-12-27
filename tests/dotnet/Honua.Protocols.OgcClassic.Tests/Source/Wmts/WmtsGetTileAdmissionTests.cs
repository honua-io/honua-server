// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wmts;

[Collection("Database")]
[Protocol(TestProtocols.Wmts10)]
public sealed class WmtsGetTileAdmissionTests
{
    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task GetTile_RendererBusy_WaitsWithoutHeavySlotAndRejectsQueueOverflow()
    {
        var limiter = new RasterRenderCapacityLimiter(2, 1024 * 1024, TimeSpan.FromSeconds(30));
        await using var fixture = CreateFixture(limiter);
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        using var held = await limiter.TryAcquireAsync(512, 512, CancellationToken.None);
        held.Should().NotBeNull();

        var pending = GetTileAsync(fixture);
        while (!pending.IsCompleted && gate.WaitingOperations == 0 && gate.ActiveOperations == 0)
        {
            await Task.Delay(1);
        }

        var waiting = gate.WaitingOperations;
        var active = gate.ActiveOperations;
        using var overflow = await GetTileAsync(fixture);
        held!.Dispose();
        using var tile = await pending;

        waiting.Should().Be(1);
        active.Should().Be(0);
        overflow.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        overflow.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(7));
        tile.StatusCode.Should().Be(HttpStatusCode.OK);
        tile.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Wmts)]
    [InterfaceOperation(TestProtocols.Wmts10, "GetTile")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMTS")]
    public async Task GetTile_QuerySlotRefused_Returns503WithRetryAfterWithoutHoldingRenderSlot()
    {
        var timeout = TimeSpan.FromSeconds(3);
        await using var fixture = CreateQuerySlotFixture(timeout);
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();

        await using var scope = fixture.Services.CreateAsyncScope();
        await using (await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()
            .OpenConnectionAsync(CancellationToken.None))
        {
            using var refused = await GetTileAsync(fixture, "&TILEMATRIX=1");
            var body = await refused.Content.ReadAsStringAsync();
            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, body);
            refused.Headers.RetryAfter!.Delta.Should().Be(timeout);
            body.Should().Contain("NoApplicableCode").And.NotContain("query slot");
            gate.ActiveOperations.Should().Be(0);
            gate.WaitingOperations.Should().Be(0);
        }

        using var recovered = await GetTileAsync(fixture, "&TILEMATRIX=1");
        recovered.StatusCode.Should().Be(HttpStatusCode.OK);
        recovered.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    private static WebAppFixture CreateQuerySlotFixture(TimeSpan timeout)
        => new WebAppFixture().ConfigureServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(_ => new QueryConcurrencyGate(new ConnectionLimits
            {
                MaxConcurrentQueries = 1,
                ConnectionAcquisitionTimeoutSeconds = (int)timeout.TotalSeconds
            })));
            services.Replace(ServiceDescriptor.Scoped<IDatabaseConnectionProvider>(Gated));
            services.Replace(ServiceDescriptor.Scoped<IAdoNetDatabaseConnectionProvider>(Gated));
            services.Replace(ServiceDescriptor.Scoped<IPrimaryDatabaseConnectionProvider>(Gated));

            static CachingDatabaseConnectionProvider Gated(IServiceProvider provider)
                => provider.GetRequiredService<CachingDatabaseConnectionProvider>();
        });

    private static WebAppFixture CreateFixture(RasterRenderCapacityLimiter limiter)
    {
        var memory = Substitute.For<IMemoryPressureProbe>();
        memory.Sample().Returns(new MemoryPressureSnapshot(1L << 30, 2L << 30));
        var settings = new Dictionary<string, string?>
        {
            ["Limits:HeavyWork:MaxConcurrentOperations"] = "2",
            ["Limits:HeavyWork:MaxQueuedOperations"] = "2",
            ["Limits:HeavyWork:AcquireTimeoutMs"] = "0",
            ["Limits:HeavyWork:RetryAfterSeconds"] = "7"
        };
        return new WebAppFixture().OverrideConfiguration(settings).ReplaceService(memory).ReplaceService(limiter);
    }

    private static Task<HttpResponseMessage> GetTileAsync(WebAppFixture fixture, string matrix = "&TILEMATRIX=0")
        => fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad" +
            matrix + "&TILEROW=0&TILECOL=0");
}
