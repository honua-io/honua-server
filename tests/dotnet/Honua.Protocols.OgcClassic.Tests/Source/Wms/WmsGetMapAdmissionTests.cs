// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class WmsGetMapAdmissionTests
{
    [IntegrationTheory]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [InlineData(null)]
    [InlineData("0")]
    public async Task GetMap_HeavyWorkSlotOccupied_DefaultWaitsButExplicitZeroSheds(string? configuredTimeout)
    {
        var settings = new Dictionary<string, string?> { ["Limits:HeavyWork:MaxConcurrentOperations"] = "1" };
        if (configuredTimeout is not null)
        {
            settings["Limits:HeavyWork:AcquireTimeoutMs"] = configuredTimeout;
        }

        var memory = Substitute.For<IMemoryPressureProbe>();
        memory.Sample().Returns(new MemoryPressureSnapshot(1L << 30, 2L << 30));
        await using var fixture = new WebAppFixture().OverrideConfiguration(settings).ReplaceService(memory);
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        gate.MaxConcurrency.Should().Be(1);
        using var active = await gate.TryAcquireAsync("mapserver.export");
        active.IsAdmitted.Should().BeTrue();

        var pending = fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap" +
            $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&CRS=EPSG:4326&BBOX=-90,-180,90,180&WIDTH=64&HEIGHT=64&FORMAT=image/png");
        while (!pending.IsCompleted && gate.WaitingOperations == 0)
        {
            await Task.Delay(1);
        }

        active.Dispose();
        using var response = await pending;
        if (configuredTimeout is null)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        }
        else
        {
            response.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(2));
            (await response.Content.ReadAsStringAsync()).Should().Contain("service_unavailable");
        }

        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
    }
}
