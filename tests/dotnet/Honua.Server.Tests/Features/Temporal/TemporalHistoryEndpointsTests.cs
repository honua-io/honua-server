// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Temporal;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class TemporalHistoryEndpointsTests : IAsyncLifetime
{
    private const string ServiceId = "svc-temporal";
    private const int TemporalLayerId = 10;
    private const int NonTemporalLayerId = 11;

    private readonly FakeChangeTracker _changeTracker = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public TemporalHistoryEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.RemoveAll<IMetadataV2GraphStore>();
                services.AddSingleton(_ => new TestMetadataV2GraphProvider(BuildTemporalGraph()));
                services.AddSingleton<IMetadataV2GraphProvider>(sp =>
                    sp.GetRequiredService<TestMetadataV2GraphProvider>());
                services.AddSingleton<IMetadataV2GraphStore>(sp =>
                    sp.GetRequiredService<TestMetadataV2GraphProvider>());

                services.RemoveAll<IChangeTracker>();
                services.AddScoped<IChangeTracker>(_ => _changeTracker);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [SecurityTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WithoutAuthentication_ReturnsUnauthorized()
    {
        using var anonymous = _fixture.CreateClient();
        using var response = await anonymous.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=1");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/capabilities")]
    public async Task Capability_ForTemporalLayer_ReportsHistorySupported()
    {
        _changeTracker.CurrentGeneration = 42;

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await ReadJsonAsync(response);
        var root = json.RootElement;

        root.GetProperty("supportsHistory").GetBoolean().Should().BeTrue();
        root.GetProperty("supportsAsOf").GetBoolean().Should().BeTrue();
        root.GetProperty("temporalColumn").GetString().Should().Be("valid_from");
        root.GetProperty("cursorKind").GetString().Should().Be("Generation");
        root.GetProperty("currentGeneration").GetInt64().Should().Be(42);

        // Slices 2-5 are implemented: a history-capable layer now advertises diff/timeline/attribution/
        // rollback support through the capability flags.
        var deferred = root.GetProperty("deferred");
        deferred.GetProperty("supportsDiff").GetBoolean().Should().BeTrue();
        deferred.GetProperty("supportsTimeline").GetBoolean().Should().BeTrue();
        deferred.GetProperty("supportsAttribution").GetBoolean().Should().BeTrue();
        deferred.GetProperty("supportsRollback").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/capabilities")]
    public async Task Capability_ForNonTemporalLayer_ReportsHistoryUnsupported()
    {
        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{NonTemporalLayerId}/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await ReadJsonAsync(response);
        json.RootElement.GetProperty("supportsHistory").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("supportsAsOf").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/capabilities")]
    public async Task Capability_ForUnknownLayer_ReturnsNotFound()
    {
        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/9999/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_ForTemporalLayer_ReturnsCollapsedChanges()
    {
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _changeTracker.CurrentGeneration = 5;
        _changeTracker.ChangesSince = sinceGeneration => sinceGeneration == 2
            ?
            [
                new FeatureChange
                {
                    ChangeId = 1, Generation = 3, LayerId = TemporalLayerId, ObjectId = 100,
                    Operation = FeatureChangeOperation.Insert, ChangedAt = changedAt
                },
                new FeatureChange
                {
                    ChangeId = 2, Generation = 4, LayerId = TemporalLayerId, ObjectId = 200,
                    Operation = FeatureChangeOperation.Delete, ChangedAt = changedAt
                }
            ]
            : [];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=2");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await ReadJsonAsync(response);
        var root = json.RootElement;

        root.GetProperty("resolvedGeneration").GetInt64().Should().Be(2);
        root.GetProperty("currentGeneration").GetInt64().Should().Be(5);
        root.GetProperty("requestedCursorKind").GetString().Should().Be("Generation");

        var features = root.GetProperty("features");
        features.GetArrayLength().Should().Be(2);

        var insert = features[0];
        insert.GetProperty("objectId").GetInt64().Should().Be(100);
        insert.GetProperty("operation").GetString().Should().Be("Insert");

        var delete = features[1];
        delete.GetProperty("objectId").GetInt64().Should().Be(200);
        delete.GetProperty("operation").GetString().Should().Be("Delete");
        // Deleted features expose no attribute snapshot in slice 1.
        delete.TryGetProperty("attributes", out var deletedAttrs).Should().BeFalse();
        _ = deletedAttrs;
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_PassesItsPageBoundIntoTheChangeLogRead()
    {
        _changeTracker.CurrentGeneration = 5;
        _changeTracker.ChangesSince = _ => [DeletedChange(1, 200), DeletedChange(2, 201)];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=0&limit=1");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var page = await ReadJsonAsync(response);
        page.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
        page.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        _changeTracker.WindowLimit.Should().Be(2);

        var capped = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=0&limit=50000");
        capped.StatusCode.Should().Be(HttpStatusCode.OK);
        _changeTracker.WindowLimit.Should().Be(10001);
    }

    private static FeatureChange DeletedChange(long generation, long objectId) => new()
    {
        ChangeId = generation,
        Generation = generation,
        LayerId = TemporalLayerId,
        ObjectId = objectId,
        Operation = FeatureChangeOperation.Delete,
        ChangedAt = DateTimeOffset.UtcNow
    };

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WhenChangesArriveAfterGenerationCapture_DefersThemToNextWindow()
    {
        _changeTracker.CurrentGeneration = 5;
        _changeTracker.ChangesSince = _ =>
        [
            new FeatureChange
            {
                ChangeId = 1, Generation = 4, LayerId = TemporalLayerId, ObjectId = 200,
                Operation = FeatureChangeOperation.Delete, ChangedAt = DateTimeOffset.UtcNow
            },
            new FeatureChange
            {
                ChangeId = 2, Generation = 6, LayerId = TemporalLayerId, ObjectId = 300,
                Operation = FeatureChangeOperation.Delete, ChangedAt = DateTimeOffset.UtcNow
            }
        ];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=2");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var first = await ReadJsonAsync(response);
        first.RootElement.GetProperty("currentGeneration").GetInt64().Should().Be(5);
        first.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("objectId").GetInt64()).Should().Equal(200);
        _changeTracker.ThroughGeneration.Should().Be(5);

        _changeTracker.CurrentGeneration = 6;
        var nextResponse = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=5");
        nextResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var next = await ReadJsonAsync(nextResponse);
        next.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetProperty("objectId").GetInt64()).Should().Equal(300);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WhenChangesExceedLimit_PagesWithCursorWithoutLossOrDuplicates()
    {
        _changeTracker.CurrentGeneration = 5;
        _changeTracker.ChangesSince = _ =>
        [
            DeletedChange(3, 100), DeletedChange(3, 200),
            DeletedChange(4, 300), DeletedChange(4, 400),
            DeletedChange(5, 500), DeletedChange(6, 600)
        ];

        using var page1 = await ReadAsOfOkAsync("generation=2&limit=2");
        page1.RootElement.GetProperty("currentGeneration").GetInt64().Should().Be(5);
        page1.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        var cursor1 = page1.RootElement.GetProperty("nextCursor").GetString();
        cursor1.Should().NotBeNullOrWhiteSpace();
        var collected = ReadFeatureObjectIds(page1.RootElement).ToList();

        _changeTracker.CurrentGeneration = 6;

        using var page2 = await ReadAsOfOkAsync($"generation=2&limit=2&cursor={Uri.EscapeDataString(cursor1!)}");
        page2.RootElement.GetProperty("currentGeneration").GetInt64().Should().Be(5);
        page2.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        var cursor2 = page2.RootElement.GetProperty("nextCursor").GetString();
        cursor2.Should().NotBeNullOrWhiteSpace();
        collected.AddRange(ReadFeatureObjectIds(page2.RootElement));

        using var page3 = await ReadAsOfOkAsync($"generation=2&limit=2&cursor={Uri.EscapeDataString(cursor2!)}");
        page3.RootElement.GetProperty("currentGeneration").GetInt64().Should().Be(5);
        page3.RootElement.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        page3.RootElement.TryGetProperty("nextCursor", out _).Should().BeFalse();
        collected.AddRange(ReadFeatureObjectIds(page3.RootElement));

        collected.Should().Equal(100, 200, 300, 400, 500);

        using var nextWindow = await ReadAsOfOkAsync("generation=5&limit=2");
        nextWindow.RootElement.GetProperty("currentGeneration").GetInt64().Should().Be(6);
        nextWindow.RootElement.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        ReadFeatureObjectIds(nextWindow.RootElement).Should().Equal(600);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WithMalformedCursor_ReturnsBadRequest()
    {
        using var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=2&cursor=not-a-cursor");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    private async Task<JsonDocument> ReadAsOfOkAsync(string query)
    {
        using var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?{query}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    private static IEnumerable<long> ReadFeatureObjectIds(JsonElement root)
        => root.GetProperty("features").EnumerateArray().Select(static feature => feature.GetProperty("objectId").GetInt64());

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WhenUnchanged_ReturnsEmptyDeterministically()
    {
        _changeTracker.CurrentGeneration = 7;
        _changeTracker.ChangesSince = _ => [];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=7");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await ReadJsonAsync(response);
        json.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
        json.RootElement.GetProperty("resolvedGeneration").GetInt64().Should().Be(7);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_ForNonTemporalLayer_ReturnsConflict()
    {
        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{NonTemporalLayerId}/as-of?generation=0");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WithBothCursors_ReturnsBadRequest()
    {
        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?generation=1&timestamp=2026-05-01T00:00:00Z");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    public async Task AsOf_WithTimestampCursor_ReturnsBadRequest()
    {
        // Slice 1 keys on the change-tracker generation only; there is no timestamp -> generation
        // index, so a timestamp cursor must be rejected with a 400 rather than silently treated as
        // generation 0 (which would return the full change feed even for a future timestamp).
        // Make the full feed non-empty so a regression to generation-0 behavior would be observable.
        _changeTracker.CurrentGeneration = 5;
        _changeTracker.ChangesSince = sinceGeneration => sinceGeneration == 0
            ?
            [
                new FeatureChange
                {
                    ChangeId = 1, Generation = 1, LayerId = TemporalLayerId, ObjectId = 100,
                    Operation = FeatureChangeOperation.Insert,
                    ChangedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)
                }
            ]
            : [];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/as-of?timestamp=2099-01-01T00:00:00Z");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTheory]
    [InlineData("as-of?generation=abc", "generation")]
    [InlineData("as-of?limit=abc", "limit")]
    [InlineData("as-of?limit=%20", "limit")]
    [InlineData("diff?from=1&limit=abc", "limit")]
    [InlineData("features/abc/timeline", "featureId")]
    [InlineData("features/100/timeline?limit=abc", "limit")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/features/{featureId}/timeline")]
    public async Task Read_MalformedWholeNumber_ReturnsProblemNamingTheValue(string request, string valueName)
    {
        using var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/{request}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = await ReadJsonAsync(response);
        problem.RootElement.GetProperty("detail").GetString().Should().Contain($"'{valueName}'");
    }

    [IntegrationTheory]
    [InlineData("PUT", "as-of")]
    [InlineData("DELETE", "diff?from=1")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/as-of")]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Read_WrongMethod_ReturnsProblemWithAllow(string method, string request)
    {
        using var message = new HttpRequestMessage(new HttpMethod(method),
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/{request}");
        using var response = await _client.SendAsync(message);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.Should().Contain("GET");
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(content);
    }

    private static MetadataV2Graph BuildTemporalGraph()
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService(ServiceId, ServiceId, accessPolicy: new Honua.Core.Features.Security.Domain.AccessPolicy { AllowAnonymous = true });

        builder
            .AddResource("res-temporal", "temporal-layer")
            .AddStorageBinding(
                "binding-temporal",
                "res-temporal",
                "temporal_features",
                storageLayerId: TemporalLayerId,
                options: new Dictionary<string, JsonElement>
                {
                    ["temporalColumn"] = JsonSerializer.SerializeToElement("valid_from")
                })
            .AddPublication(
                id: "pub-temporal",
                serviceId: ServiceId,
                resourceId: "res-temporal",
                layerIndex: TemporalLayerId,
                serviceLocalId: TemporalLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        builder
            .AddResource("res-plain", "plain-layer")
            .AddStorageBinding(
                "binding-plain",
                "res-plain",
                "plain_features",
                storageLayerId: NonTemporalLayerId)
            .AddPublication(
                id: "pub-plain",
                serviceId: ServiceId,
                resourceId: "res-plain",
                layerIndex: NonTemporalLayerId,
                serviceLocalId: NonTemporalLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return builder.Build();
    }

    private sealed class FakeChangeTracker : IChangeTracker
    {
        public long CurrentGeneration { get; set; }

        public Func<long, IReadOnlyList<FeatureChange>> ChangesSince { get; set; } = _ => [];

        public long? ThroughGeneration { get; private set; }

        public int? WindowLimit { get; private set; }

        public async Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
            FeatureChangeWindow window,
            CancellationToken cancellationToken = default)
        {
            WindowLimit = window.Limit;
            var changes = await GetChangesInWindowAsync(
                window.SinceGeneration, window.ThroughGeneration, window.LayerIds, null, cancellationToken);
            if (window.AfterGeneration is { } afterGeneration)
            {
                var afterObjectId = window.AfterObjectId ?? -1L;
                changes = changes
                    .Where(change => change.Generation > afterGeneration
                        || (change.Generation == afterGeneration && change.ObjectId > afterObjectId))
                    .ToArray();
            }

            return [.. changes
                .OrderBy(static change => change.Generation)
                .ThenBy(static change => change.ObjectId)
                .Take(window.Limit)];
        }

        public Task<IReadOnlyList<FeatureChange>> GetChangesInWindowAsync(
            long sinceGeneration,
            long throughGeneration,
            int[] layerIds,
            string? excludeOriginReplicaId,
            CancellationToken cancellationToken = default)
        {
            ThroughGeneration = throughGeneration;
            IReadOnlyList<FeatureChange> changes = ChangesSince(sinceGeneration)
                .Where(change => change.Generation > sinceGeneration && change.Generation <= throughGeneration)
                .ToArray();
            return Task.FromResult(changes);
        }

        public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentGeneration);

        public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
            long sinceGeneration,
            int[] layerIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ChangesSince(sinceGeneration));
    }
}
