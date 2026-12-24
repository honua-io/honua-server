// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Providers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Wms)]
public sealed class WmsRegisteredGetMapTests : WmsRegisteredGetMapTestBase
{
    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_WaitingForAdmission_HasReadTheStyleButNotTheRowPolicies()
    {
        using var client = Fixture.CreateClient();
        using var listener = CaptureRoundTrips();

        using var response = await GetMapBehindFullSlotsAsync(client, ParcelsUrl, () =>
        {
            AssertStyleReadOnceWithMasks();
            RequestRoundTrips().Should().ContainSingle();
        });

        (await ReadCentrePixelAsync(response)).Should().Be(ParcelsColor);
        AssertStyleReadOnceWithMasks();
        var trips = RequestRoundTrips();
        trips.Should().HaveCount(2, "the registered source is read on its own connection");
        trips[1].Should().Contain(RowPolicyTable).And.Contain(MaskTable);
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_Shed_ReadsNoRowPolicies()
    {
        using var client = Fixture.CreateClient();
        var gate = Fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        var active = await OccupySlotsAsync(gate);
        using var stopWaiting = new CancellationTokenSource();
        Task[] waiters = [];
        try
        {
            waiters = [.. Enumerable.Range(0, QueuedOperations)
                .Select(_ => gate.TryAcquireAsync("staticmap.render", stopWaiting.Token).AsTask())];
            gate.WaitingOperations.Should().Be(QueuedOperations);
            using var listener = CaptureRoundTrips();

            using var response = await client.GetAsync(ParcelsUrl);

            (await response.Content.ReadAsStringAsync()).Should().Contain("service_unavailable");
            RequestRoundTrips().Should().ContainSingle();
            AssertStyleReadOnceWithMasks();
        }
        finally
        {
            await stopWaiting.CancelAsync();
            await Task.WhenAll(waiters).ContinueWith(static _ => { }, TaskScheduler.Default);
            active.ForEach(static slot => slot.Dispose());
        }
    }

    [IntegrationTheory]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [InlineData("BBOX=-122.391,37.779,-122.389,37.781", "BBOX=1,1,0,0", "InvalidParameterValue")]
    [InlineData("WIDTH=64", "WIDTH=4097", "InvalidParameterValue")]
    [InlineData("HEIGHT=64", "HEIGHT=0", "InvalidParameterValue")]
    [InlineData("CRS=CRS:84", "CRS=unknown", "InvalidCRS")]
    [InlineData("FORMAT=image/png", "FORMAT=image/tiff", "InvalidFormat")]
    public async Task GetMap_InvalidParameter_IsRefusedWithoutReadingTheStyle(string valid, string invalid, string code)
    {
        using var client = Fixture.CreateClient();
        using var listener = CaptureRoundTrips();

        using var response = await client.GetAsync(ParcelsUrl.Replace(valid, invalid, StringComparison.Ordinal));

        await AssertServiceExceptionAsync(response, code);
        TripsReading(StyleTable).Should().BeEmpty();
        TripsReading(RegistrationTable).Should().BeEmpty();
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_StyleReadBeforeTheSlot_IsTimedOnTheRenderSpan()
    {
        var renderSpans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == HonuaTelemetry.ActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span =>
            {
                if (span.OperationName == HonuaTelemetry.Activities.MapRender &&
                    span.GetTagItem(HonuaTelemetry.Tags.ServiceId) is ProviderSmokeGraph.ServiceName)
                {
                    renderSpans.Enqueue(span);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var client = Fixture.CreateClient();

        using var response = await client.GetAsync(ParcelsUrl);

        (await ReadCentrePixelAsync(response)).Should().Be(ParcelsColor);
        renderSpans.Should().ContainSingle()
            .Which.GetTagItem(RasterRenderTrace.Style).Should().BeOfType<double>().Which.Should().BePositive();
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_SeveralLayers_ReadsEachStyleInsideTheSlot()
    {
        PublishGraph(AddRoads(BuildParcelsGraph()));
        using var client = Fixture.CreateClient();
        using var listener = CaptureRoundTrips();

        using var response = await GetMapBehindFullSlotsAsync(
            client, $"{GetMapUrl}{ParcelsLayer},{RoadsLayer}", () => TripsReading(StyleTable).Should().BeEmpty());

        (await ReadCentrePixelAsync(response)).Should().Be(RoadsColor, "the last requested layer is drawn on top");
        TripsReading(StyleTable).Should().HaveCount(2);
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_OneOfSeveralPublishedLayers_ReadsAndDrawsOnlyTheRequestedStyle()
    {
        PublishGraph(AddRoads(BuildParcelsGraph()));
        using var client = Fixture.CreateClient();
        foreach (var (layer, color) in new[] { (ParcelsLayer, ParcelsColor), (RoadsLayer, RoadsColor) })
        {
            using var listener = CaptureRoundTrips();
            using var response = await GetMapBehindFullSlotsAsync(client, GetMapUrl + layer, AssertStyleReadOnceWithMasks);

            (await ReadCentrePixelAsync(response)).Should().Be(color);
            AssertStyleReadOnceWithMasks();
        }
    }
}
