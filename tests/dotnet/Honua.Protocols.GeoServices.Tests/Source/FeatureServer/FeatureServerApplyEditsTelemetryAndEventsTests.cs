// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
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
        var logs = new RecordingLoggerProvider();
        var activities = new ConcurrentBag<Activity>();
        using var listener = CaptureApplyEditsActivities(activities);

        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        await RunWithFixtureAsync(fixture, async app =>
        {
            using var content = new StringContent(
                """{"updates":[{"attributes":{"objectid":999999,"name":"ghost"}}],"rollbackOnFailure":false}""",
                Encoding.UTF8,
                "application/json");
            var response = await app.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
            response.Be200Ok();

            activities.Should().Contain(activity => activity.Status == ActivityStatusCode.Error);
            var expectedCode = GeoServicesEditErrorCodes.NotFound.ToString(CultureInfo.InvariantCulture);
            logs.Entries.Should().Contain(entry =>
                entry.Level == LogLevel.Warning && entry.Message.Contains(expectedCode, StringComparison.Ordinal));
        });
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_ValidationRollback_MarksActivityErrorAndLogsWarningWithCause()
    {
        var logs = new RecordingLoggerProvider();
        var activities = new ConcurrentBag<Activity>();
        using var listener = CaptureApplyEditsActivities(activities);

        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        await RunWithFixtureAsync(fixture, async app =>
        {
            using var content = new StringContent(
                """{"updates":[{"attributes":{"objectid":-1,"name":"bad"}}],"rollbackOnFailure":true}""",
                Encoding.UTF8,
                "application/json");
            var response = await app.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
            response.Be200Ok();

            activities.Should().Contain(activity => activity.Status == ActivityStatusCode.Error);
            var expectedCode = GeoServicesEditErrorCodes.InvalidObjectId.ToString(CultureInfo.InvariantCulture);
            logs.Entries.Should().Contain(entry =>
                entry.Level == LogLevel.Warning && entry.Message.Contains(expectedCode, StringComparison.Ordinal));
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
            .ReplaceService<IFeatureChangeEventPublisher>(publisher);
        fixture.UseInMemoryFeatureProvider(featureStore);

        await RunWithFixtureAsync(fixture, async app =>
        {
            var createdId = await AddFeatureAsync(app, "moved-feature");
            await UpdateFeatureAsync(app,
                $$$"""{"updates":[{"attributes":{"objectid":{{{createdId}}},"name":"moved-feature"},"geometry":{"x":-122.42,"y":37.78,"spatialReference":{"wkid":4326}}}]}""");
            await UpdateFeatureAsync(app,
                $$$"""{"updates":[{"attributes":{"objectid":{{{createdId}}},"name":"renamed-only"}}]}""");

            published.Should().HaveCount(3);
            published[0].Should().Match<FeatureChangeEventRequest>(e =>
                e.Operation == "create" && e.GeometryChanged && e.GeometrySrid == 4326 && e.GeometryJson != null);
            published[1].Should().Match<FeatureChangeEventRequest>(e =>
                e.Operation == "update" && e.GeometryChanged && e.GeometrySrid == 4326 && e.GeometryJson != null);
            published[2].Should().Match<FeatureChangeEventRequest>(e =>
                e.Operation == "update" && !e.GeometryChanged);
        });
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
            ShouldListenTo = source => source.Name == HonuaTelemetry.ActivitySourceName,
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
            $$$"""{"adds":[{"attributes":{"name":"{{{name}}}"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]}""",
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

    private sealed record LogRecord(LogLevel Level, string Message);

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentBag<LogRecord> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Entries);

        public void Dispose() { }
    }

    private sealed class RecordingLogger(ConcurrentBag<LogRecord> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => entries.Add(new LogRecord(logLevel, formatter(state, exception)));
    }
}
