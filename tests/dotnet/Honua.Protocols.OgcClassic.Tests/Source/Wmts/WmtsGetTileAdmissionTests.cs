// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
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

    private static Task<HttpResponseMessage> GetTileAsync(WebAppFixture fixture)
        => fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMTS?SERVICE=WMTS&REQUEST=GetTile&VERSION=1.0.0" +
            $"&LAYER={WebAppFixture.TestOgcLayerName}&STYLE=default&FORMAT=image/png&TILEMATRIXSET=WebMercatorQuad" +
            "&TILEMATRIX=0&TILEROW=0&TILECOL=0");
}
