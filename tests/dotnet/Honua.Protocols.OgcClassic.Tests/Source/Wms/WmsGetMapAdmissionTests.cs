// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Infrastructure.Rendering;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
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

        await using var fixture = CreateFixture(settings);
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        gate.MaxConcurrency.Should().Be(1);
        using var active = await gate.TryAcquireAsync("mapserver.export");
        active.IsAdmitted.Should().BeTrue();

        var pending = GetMapAsync(fixture);
        await WaitForAdmissionAsync(pending, gate, initialWaiters: 0);

        active.Dispose();
        using var response = await pending;
        if (configuredTimeout is null)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        }
        else
        {
            await AssertShedAsync(response);
        }

        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
    }

    [IntegrationTheory]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("2")]
    public async Task GetMap_OneActiveAndOneWaiting_HonorsConfiguredQueueLimit(string? queueLimit)
    {
        await using var fixture = CreateQueueFixture(queueLimit);
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        using var active = await gate.TryAcquireAsync("mapserver.export");
        var firstWaiter = gate.TryAcquireAsync("staticmap.render").AsTask();
        gate.WaitingOperations.Should().Be(1);

        var pending = GetMapAsync(fixture);
        await WaitForAdmissionAsync(pending, gate, initialWaiters: 1);

        active.Dispose();
        using (var first = await firstWaiter)
        {
            first.IsAdmitted.Should().BeTrue();
        }

        using var response = await pending;
        if (queueLimit != "1")
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        }
        else
        {
            await AssertShedAsync(response);
        }

        gate.ActiveOperations.Should().Be(0);
        gate.WaitingOperations.Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_AnonymousCallersAtTheirShare_ShedsAnonymousRequestsAndServesSignedInOnes()
    {
        await using var fixture = CreateFixture(new Dictionary<string, string?>
        {
            ["Limits:HeavyWork:MaxConcurrentOperations"] = "4",
            ["Limits:HeavyWork:AcquireTimeoutMs"] = "0"
        }).WithTestAuthorization();
        await fixture.InitializeAsync();
        var gate = fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        for (var source = 1; source <= 4; source++)
        {
            using var anonymous = WorkCaller.Begin(new WorkCaller($"203.0.113.{source}", IsSignedIn: false));
            await gate.TryAcquireAsync("wms.getmap");
        }

        using var anonymousClient = fixture.CreateClient();
        using var anonymousResponse = await anonymousClient.GetAsync(GetMapPath);
        using var signedInClient = fixture.CreateAdminClient();
        using var signedInResponse = await signedInClient.GetAsync(GetMapPath);

        await AssertShedAsync(anonymousResponse);
        signedInResponse.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    private static async Task WaitForAdmissionAsync(Task request, HeavyWorkAdmissionGate gate, int initialWaiters)
    {
        while (!request.IsCompleted && gate.WaitingOperations == initialWaiters)
        {
            await Task.Delay(1);
        }
    }

    private static async Task AssertShedAsync(HttpResponseMessage response)
    {
        response.Headers.RetryAfter?.Delta.Should().Be(TimeSpan.FromSeconds(2));
        (await response.Content.ReadAsStringAsync()).Should().Contain("service_unavailable");
    }

    private static WebAppFixture CreateQueueFixture(string? queueLimit)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Limits:HeavyWork:MaxConcurrentOperations"] = "1",
            ["Limits:HeavyWork:AcquireTimeoutMs"] = "5000"
        };
        if (queueLimit is not null)
        {
            settings["Limits:HeavyWork:MaxQueuedOperations"] = queueLimit;
        }

        return CreateFixture(settings);
    }

    private static WebAppFixture CreateFixture(Dictionary<string, string?> settings)
    {
        var memory = Substitute.For<IMemoryPressureProbe>();
        memory.Sample().Returns(new MemoryPressureSnapshot(1L << 30, 2L << 30));
        return new WebAppFixture().OverrideConfiguration(settings).ReplaceService(memory);
    }

    private static Task<HttpResponseMessage> GetMapAsync(WebAppFixture fixture) => fixture.Client.GetAsync(GetMapPath);

    private static string GetMapPath =>
        $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap" +
        $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&CRS=EPSG:4326&BBOX=-90,-180,90,180&WIDTH=64&HEIGHT=64&FORMAT=image/png";
}
