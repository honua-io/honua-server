// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Events;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.ApplyEdits)]
public sealed class FeatureServerApplyEditsTelemetryAndEventsTests
{
    private const string ServiceId = "test";
    private const int LayerId = 0;

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_AllRowFailure_MarksActivityErrorAndLogsWarningWithCause()
    {
        var (logProvider, logger) = CreateRecordingLogger();
        var activities = new ConcurrentBag<Activity>();
        using var listener = CaptureApplyEditsActivities(activities);

        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder => builder.ConfigureLogging(logging => logging.AddProvider(logProvider)));
        await RunWithFixtureAsync(fixture, async app =>
        {
            using var content = new StringContent(
                """{"updates":[{"attributes":{"objectid":999999,"name":"ghost"}}],"rollbackOnFailure":false}""",
                Encoding.UTF8,
                "application/json");
            var traceId = await PostTracedApplyEditsAsync(app, content);

            activities.Should().ContainSingle(activity => activity.TraceId == traceId)
                .Which.Status.Should().Be(ActivityStatusCode.Error);
            HasFailedEditsWarning(logger, GeoServicesEditErrorCodes.NotFound)
                .Should().BeTrue();
        });
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_ValidationRollback_MarksActivityErrorAndLogsWarningWithCause()
    {
        var (logProvider, logger) = CreateRecordingLogger();
        var activities = new ConcurrentBag<Activity>();
        using var listener = CaptureApplyEditsActivities(activities);

        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder => builder.ConfigureLogging(logging => logging.AddProvider(logProvider)));
        await RunWithFixtureAsync(fixture, async app =>
        {
            using var content = new StringContent(
                """{"updates":[{"attributes":{"objectid":-1,"name":"bad"}}],"rollbackOnFailure":true}""",
                Encoding.UTF8,
                "application/json");
            var traceId = await PostTracedApplyEditsAsync(app, content);

            activities.Should().ContainSingle(activity => activity.TraceId == traceId)
                .Which.Status.Should().Be(ActivityStatusCode.Error);
            HasFailedEditsWarning(logger, GeoServicesEditErrorCodes.InvalidObjectId)
                .Should().BeTrue();
        });
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_InlineChangeEvents_PropagateGeometryChangedAndLayerSrid()
    {
        var featureStore = new TestFeatureStore();
        var published = new List<FeatureChangeEventRequest>();
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        publisher.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => { published.Add(call.Arg<FeatureChangeEventRequest>()); return Task.CompletedTask; });

        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureReader>(featureStore)
            .ReplaceService<IFeatureWriter>(featureStore)
            .ReplaceService<IOutboxCapabilityProvider>(Substitute.For<IOutboxCapabilityProvider>())
            .ReplaceService<IFeatureChangeEventPublisher>(publisher);
        fixture.UseInMemoryFeatureProvider(featureStore);

        await RunWithFixtureAsync(fixture, async app =>
        {
            var createdId = await AddFeatureAsync(app, "moved-feature");
            await UpdateFeatureAsync(app,
                $$$$"""{"updates":[{"attributes":{"objectid":{{{{createdId}}}},"name":"moved-feature"},"geometry":{"x":-122.42,"y":37.78,"spatialReference":{"wkid":4326}}}]}""");
            await UpdateFeatureAsync(app,
                $$$$"""{"updates":[{"attributes":{"objectid":{{{{createdId}}}},"name":"renamed-only"}}]}""");

            published.Should().HaveCount(3);
            published[0].Should().Match<FeatureChangeEventRequest>(e =>
                e.Operation == "create" && e.GeometryChanged && e.GeometrySrid == 4326 && e.GeometryJson != null);
            published[1].Should().Match<FeatureChangeEventRequest>(e =>
                e.Operation == "update" && e.GeometryChanged && e.GeometrySrid == 4326 && e.GeometryJson != null);
            published[2].Should().Match<FeatureChangeEventRequest>(e =>
                e.Operation == "update" && !e.GeometryChanged);
        });
    }

    private static (ILoggerProvider Provider, ILogger Logger) CreateRecordingLogger()
    {
        var provider = Substitute.For<ILoggerProvider>();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        provider.CreateLogger(Arg.Any<string>()).Returns(logger);
        return (provider, logger);
    }

    private static bool HasFailedEditsWarning(ILogger logger, int firstErrorCode)
    {
        var errorCodeText = string.Create(CultureInfo.InvariantCulture, $"(first error code: {firstErrorCode})");
        return logger.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && call.GetArguments() is [LogLevel.Warning, _, { } state, ..]
            && state.ToString() is { } message
            && message.StartsWith("ApplyEdits completed with", StringComparison.Ordinal)
            && message.Contains(errorCodeText, StringComparison.Ordinal));
    }

    private static async Task<ActivityTraceId> PostTracedApplyEditsAsync(WebAppFixture app, HttpContent content)
    {
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits")
        {
            Content = content
        };
        request.Headers.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01");
        var response = await app.Client.SendAsync(request);
        response.Be200Ok();
        return traceId;
    }

    private static async Task RunWithFixtureAsync(WebAppFixture fixture, Func<WebAppFixture, Task> test)
    {
        await fixture.InitializeAsync();
        try
        {
            fixture.EnableV2ServiceEditingCapabilities(ServiceId, ["Create", "Update", "Delete"]);
            await test(fixture);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static ActivityListener CaptureApplyEditsActivities(ConcurrentBag<Activity> captured)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "honua.feature.applyEdits")
                {
                    captured.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static async Task<long> AddFeatureAsync(WebAppFixture fixture, string name)
    {
        using var content = new StringContent(
            $$$$"""{"adds":[{"attributes":{"name":"{{{{name}}}}"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]}""",
            Encoding.UTF8,
            "application/json");
        var response = await fixture.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
        response.Be200Ok();
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize(body, FeatureServerJsonContext.Default.ApplyEditsResponse)!
            .AddResults![0].ObjectId!.Value;
    }

    private static async Task UpdateFeatureAsync(WebAppFixture fixture, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await fixture.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
        response.Be200Ok();
    }
}
