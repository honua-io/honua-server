// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Rendering;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using static Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms.WmsCqlAndHtmlTests;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Wms)]
public sealed class WmsRenderAdmissionTests
{
    private const string Map = "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=" + WmsLayerName
        + "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&FORMAT=image/png";
    private readonly ILayerStyleCatalog _catalog = Substitute.For<ILayerStyleCatalog>();
    private int _reads;

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_SingleVectorLayer_PreparesStyleAfterAdmissionBeforeReservingCanvas()
    {
        await using var services = CreateServices();
        var gate = services.GetRequiredService<HeavyWorkAdmissionGate>();
        var limiter = services.GetRequiredService<RasterRenderCapacityLimiter>();
        var admitted = 0;
        var rendererFree = false;
        _catalog.GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            admitted = gate.ActiveOperations;
            using var probe = await limiter.TryAcquireAsync(64, 64, call.Arg<CancellationToken>());
            rendererFree = probe is not null;
            return (LayerStyleDefinition?)null;
        });

        var result = await ExecuteWmsAsync(services, Map);

        result.Status.Should().Be(200);
        admitted.Should().Be(1);
        rendererFree.Should().BeTrue();
        _reads.Should().Be(1);
        await _catalog.Received(1).GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        gate.ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_HeavyWorkSaturated_ShedsBeforeStyleOrFeatureRead()
    {
        await using var services = CreateServices();
        var gate = services.GetRequiredService<HeavyWorkAdmissionGate>();
        using var busy = await gate.TryAcquireAsync("other", CancellationToken.None);

        var result = await ExecuteWmsAsync(services, Map);

        // Infrastructure errors on the WMS alias use a 1.3.0 ServiceExceptionReport.
        result.Status.Should().Be(200);
        result.ContentType.Should().StartWith("application/xml");
        System.Text.Encoding.UTF8.GetString(result.Body).Should().Contain("<ServiceException code=\"service_unavailable\"");
        _reads.Should().Be(0);
        await _catalog.DidNotReceive().GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        gate.ActiveOperations.Should().Be(1);
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_RendererSaturated_ReleasesAdmissionWithoutReadingFeatures()
    {
        await using var services = CreateServices();
        var limiter = services.GetRequiredService<RasterRenderCapacityLimiter>();
        using var busy = await limiter.TryAcquireAsync(64, 64, CancellationToken.None);

        var (response, _) = await ExecuteWmsResponseAsync(services, Map);

        response.StatusCode.Should().Be(503);
        response.Headers.RetryAfter.ToString().Should().Be("1");
        _reads.Should().Be(0);
        services.GetRequiredService<HeavyWorkAdmissionGate>().ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_StyleFailure_ReleasesAdmissionAndRenderCapacity()
    {
        await using var services = CreateServices();
        _catalog.GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LayerStyleDefinition?>(new InvalidOperationException("style lookup failed")));

        var result = await ExecuteWmsAsync(services, Map);

        result.Status.Should().Be(500);
        _reads.Should().Be(0);
        services.GetRequiredService<HeavyWorkAdmissionGate>().ActiveOperations.Should().Be(0);
        using var probe = await services.GetRequiredService<RasterRenderCapacityLimiter>().TryAcquireAsync(64, 64, CancellationToken.None);
        probe.Should().NotBeNull();
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_CancelledStyleLookup_ReturnsAdmissionAndPropagatesCancellation()
    {
        await using var services = CreateServices();
        using var cancelled = new CancellationTokenSource();
        _catalog.GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            cancelled.Cancel();
            return Task.FromCanceled<LayerStyleDefinition?>(call.Arg<CancellationToken>());
        });

        var act = () => ExecuteWmsAsync(services, Map, cancelled.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        _reads.Should().Be(0);
        services.GetRequiredService<HeavyWorkAdmissionGate>().ActiveOperations.Should().Be(0);
        using var probe = await services.GetRequiredService<RasterRenderCapacityLimiter>().TryAcquireAsync(64, 64, CancellationToken.None);
        probe.Should().NotBeNull();
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_NoHeavyWorkGate_RequiresRenderCapacityBeforeStyleLookup()
    {
        var collection = CreateWmsServices(CreateResource(), CreateSampleFeatureReader(_ => _reads++), Substitute.For<ISqlFilterTranslator>());
        collection.AddSingleton(_catalog);
        collection.AddSingleton(_ => new RasterRenderCapacityLimiter(1, 64 * 64 * 4, TimeSpan.Zero));
        await using var services = collection.BuildServiceProvider();
        using var busy = await services.GetRequiredService<RasterRenderCapacityLimiter>().TryAcquireAsync(64, 64, CancellationToken.None);

        var result = await ExecuteWmsAsync(services, Map);

        result.Status.Should().Be(503);
        _reads.Should().Be(0);
        await _catalog.DidNotReceive().GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_OutsideCrsBounds_ReturnsBlankImageWithoutStyleOrFeatureRead()
    {
        await using var services = CreateServices();
        var query = Map.Replace("BBOX=-1,-1,1,1", "BBOX=-1,93,1,94", StringComparison.Ordinal);

        var result = await ExecuteWmsAsync(services, query);

        result.Status.Should().Be(200);
        result.ContentType.Should().StartWith("image/png");
        _reads.Should().Be(0);
        await _catalog.DidNotReceive().GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        services.GetRequiredService<HeavyWorkAdmissionGate>().ActiveOperations.Should().Be(0);
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_SampledTrace_RecordsVectorRenderPhases()
    {
        await using var services = CreateServices();
        using var parent = new Activity("wms-test");
        parent.Start();
        Activity? render = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == HonuaTelemetry.ActivitySource,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == parent.TraceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
            ActivityStopped = span =>
            {
                if (span.TraceId == parent.TraceId && span.OperationName == HonuaTelemetry.Activities.MapRender)
                {
                    render = span;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var result = await ExecuteWmsAsync(services, Map);

        result.Status.Should().Be(200);
        render.Should().NotBeNull();
        foreach (var phase in new[] { "admission", "renderer_wait", "style", "metadata", "read", "draw", "encode" })
        {
            render!.GetTagItem($"honua.render.{phase}_ms").Should().BeOfType<double>()
                .Which.Should().BeGreaterThanOrEqualTo(0);
        }
    }

    private ServiceProvider CreateServices()
    {
        var services = CreateWmsServices(CreateResource(), CreateSampleFeatureReader(_ => _reads++), Substitute.For<ISqlFilterTranslator>());
        services.AddSingleton(_catalog);
        services.AddSingleton(_ => new HeavyWorkAdmissionGate(
            new HeavyWorkAdmissionOptions { MaxConcurrentOperations = 1, AcquireTimeoutMs = 0 },
            Substitute.For<IMemoryPressureProbe>()));
        services.AddSingleton(_ => new RasterRenderCapacityLimiter(1, 64 * 64 * 4, TimeSpan.FromMilliseconds(20)));
        return services.BuildServiceProvider();
    }
}
