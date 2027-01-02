// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Temporal;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed partial class TemporalHistorySliceEndpointsTests : IAsyncLifetime
{
    private const string ServiceId = "svc-temporal";
    private const int TemporalLayerId = 10;
    private const int NonTemporalLayerId = 11;
    private const int AttachmentLayerId = 12;
    private const int SourceBackedLayerId = 13;

    private readonly FakeChangeTracker _changeTracker = new();
    private readonly FakeTemporalHistoryStore _store = new();
    private readonly FakeRollbackRunner _rollbackRunner = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public TemporalHistorySliceEndpointsTests()
    {
        _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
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

                services.RemoveAll<ITemporalHistoryStore>();
                services.AddScoped<ITemporalHistoryStore>(_ => _store);

                services.RemoveAll<ITemporalRollbackRunner>();
                services.AddScoped<ITemporalRollbackRunner>(_ => _rollbackRunner);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_BetweenCheckpoints_ReturnsClassifiedChanges()
    {
        _changeTracker.CurrentGeneration = 20;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.WindowRows =
        [
            new TemporalChangeRecord(3, 100, TemporalChangeKind.Insert, changedAt,
                new TemporalAttribution("alice", TemporalAttributionSource.EditSession, "applyEdits", "sess-1")),
            new TemporalChangeRecord(5, 200, TemporalChangeKind.Update, changedAt, null),
            new TemporalChangeRecord(7, 300, TemporalChangeKind.Delete, changedAt, null),
        ];
        _store.ChangedCount = 3;

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff?from=2&to=20");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var root = (await ReadJsonAsync(response)).RootElement;

        root.GetProperty("from").GetProperty("generation").GetInt64().Should().Be(2);
        root.GetProperty("to").GetProperty("generation").GetInt64().Should().Be(20);

        var summary = root.GetProperty("summary");
        summary.GetProperty("added").GetInt32().Should().Be(1);
        summary.GetProperty("removed").GetInt32().Should().Be(1);
        summary.GetProperty("updated").GetInt32().Should().Be(1, "the update's row images were not kept");
        summary.GetProperty("total").GetInt32().Should().Be(3);

        var changes = root.GetProperty("changes");
        changes.GetArrayLength().Should().Be(3);
        changes[0].GetProperty("objectId").GetInt64().Should().Be(100);
        changes[0].GetProperty("primaryClass").GetString().Should().Be("Added");
        // Attribution (slice 4) is surfaced on the diff change.
        changes[0].GetProperty("attribution").GetProperty("actor").GetString().Should().Be("alice");
        changes[0].GetProperty("attribution").GetProperty("source").GetString().Should().Be("EditSession");
        changes[2].GetProperty("primaryClass").GetString().Should().Be("Removed");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_GeometryOnlyUpdate_ReportsGeometryChangedWithoutFieldChanges()
    {
        _changeTracker.CurrentGeneration = 20;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.WindowRows = [new TemporalChangeRecord(5, 200, TemporalChangeKind.Update, changedAt, null)];
        _store.UpdateImages =
        [
            Images(200, """{"name":"a","score":1}""", """{"name":"a","score":1}""") with { GeometryChanged = true }
        ];
        _store.ChangedCount = 1;

        var root = (await ReadJsonAsync(await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff?from=2&to=20"))).RootElement;

        var summary = root.GetProperty("summary");
        summary.GetProperty("geometryChanged").GetInt32().Should().Be(1);
        summary.GetProperty("attributeChanged").GetInt32().Should().Be(0);
        var change = root.GetProperty("changes")[0];
        change.GetProperty("primaryClass").GetString().Should().Be("GeometryChanged");
        change.GetProperty("geometryChanged").GetBoolean().Should().BeTrue();
        change.GetProperty("fieldChanges").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_AttributeUpdate_ListsOnlyTheChangedFieldsWithBothValues()
    {
        _changeTracker.CurrentGeneration = 20;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.WindowRows =
        [
            new TemporalChangeRecord(5, 200, TemporalChangeKind.Update, changedAt, null),
            new TemporalChangeRecord(6, 200, TemporalChangeKind.Update, changedAt, null),
        ];
        _store.UpdateImages =
        [
            Images(200, """{"name":"a","score":1,"cat":"x"}""", """{"name":"a","score":2,"cat":"x"}""")
        ];
        _store.ChangedCount = 1;

        var root = (await ReadJsonAsync(await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff?from=2&to=20"))).RootElement;

        root.GetProperty("summary").GetProperty("attributeChanged").GetInt32().Should().Be(1);
        root.GetProperty("summary").GetProperty("geometryChanged").GetInt32().Should().Be(0);
        var change = root.GetProperty("changes")[0];
        change.GetProperty("primaryClass").GetString().Should().Be("AttributeChanged");
        change.GetProperty("geometryChanged").GetBoolean().Should().BeFalse();
        var field = change.GetProperty("fieldChanges").EnumerateArray().Should().ContainSingle().Subject;
        field.GetProperty("field").GetString().Should().Be("score");
        field.GetProperty("oldValue").GetInt32().Should().Be(1);
        field.GetProperty("newValue").GetInt32().Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_UpdateWithoutRowImages_ReportsUpdatedWithUnknownGeometryAndNoFields()
    {
        _changeTracker.CurrentGeneration = 20;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.WindowRows = [new TemporalChangeRecord(5, 200, TemporalChangeKind.Update, changedAt, null)];
        _store.ChangedCount = 1;

        var root = (await ReadJsonAsync(await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff?from=2&to=20"))).RootElement;

        root.GetProperty("summary").GetProperty("attributeChanged").GetInt32().Should().Be(0);
        root.GetProperty("summary").GetProperty("updated").GetInt32().Should().Be(1);
        var change = root.GetProperty("changes")[0];
        change.GetProperty("primaryClass").GetString().Should().Be("Updated");
        change.GetProperty("geometryChanged").ValueKind.Should().Be(JsonValueKind.Null);
        change.GetProperty("fieldChanges").GetArrayLength().Should().Be(0);
    }

    // Row images with an unchanged geometry.
    private static TemporalUpdateImages Images(long objectId, string before, string after)
    {
        using var beforeDocument = JsonDocument.Parse(before);
        using var afterDocument = JsonDocument.Parse(after);
        return new TemporalUpdateImages
        {
            ObjectId = objectId,
            AttributesBefore = beforeDocument.RootElement.Clone(),
            AttributesAfter = afterDocument.RootElement.Clone(),
            GeometryChanged = false
        };
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_WithAnotherPage_CountsOnlyThePageInTheClassSplit()
    {
        _changeTracker.CurrentGeneration = 20;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.WindowRows = Enumerable.Range(1, 4)
            .Select(objectId => new TemporalChangeRecord(objectId + 2, objectId, TemporalChangeKind.Insert, changedAt, null))
            .ToArray();
        _store.ChangedCount = 25;

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff?from=2&to=20&limit=3");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var root = (await ReadJsonAsync(response)).RootElement;
        root.GetProperty("changes").GetArrayLength().Should().Be(3);
        root.GetProperty("summary").GetProperty("added").GetInt32().Should().Be(3,
            "the look-ahead row that detects the next page is not part of the page");
        root.GetProperty("summary").GetProperty("total").GetInt32().Should().Be(25);
        root.GetProperty("nextCursor").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_MissingFrom_ReturnsBadRequest()
    {
        _changeTracker.CurrentGeneration = 5;
        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_ForNonTemporalLayer_ReturnsConflict()
    {
        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{NonTemporalLayerId}/diff?from=0");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/features/{featureId}/timeline")]
    public async Task Timeline_ForFeature_ReturnsOrderedRevisions()
    {
        _changeTracker.CurrentGeneration = 9;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.FeatureRevisions =
        [
            new TemporalChangeRecord(2, 100, TemporalChangeKind.Insert, changedAt,
                new TemporalAttribution("bob", TemporalAttributionSource.Import, "import", "job-7")),
            new TemporalChangeRecord(6, 100, TemporalChangeKind.Update, changedAt, null),
        ];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/features/100/timeline");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var root = (await ReadJsonAsync(response)).RootElement;
        root.GetProperty("objectId").GetInt64().Should().Be(100);
        var revisions = root.GetProperty("revisions");
        revisions.GetArrayLength().Should().Be(2);
        revisions[0].GetProperty("generation").GetInt64().Should().Be(2);
        revisions[0].GetProperty("operation").GetString().Should().Be("Insert");
        revisions[0].GetProperty("attribution").GetProperty("actor").GetString().Should().Be("bob");
        revisions[1].GetProperty("operation").GetString().Should().Be("Update");
        revisions[0].GetProperty("compactedBaseline").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/features/{featureId}/timeline")]
    public async Task Timeline_WhenEarlierRevisionsWereCompacted_MarksTheOldestKeptRevisionAsBaseline()
    {
        _changeTracker.CurrentGeneration = 9;
        _changeTracker.CompactedThroughGeneration = 6;
        var changedAt = DateTimeOffset.Parse("2026-05-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _store.FeatureRevisions =
        [
            new TemporalChangeRecord(4, 100, TemporalChangeKind.Insert, changedAt, null),
            new TemporalChangeRecord(8, 100, TemporalChangeKind.Update, changedAt, null),
        ];

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/features/100/timeline");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var revisions = (await ReadJsonAsync(response)).RootElement.GetProperty("revisions");
        revisions[0].GetProperty("compactedBaseline").GetBoolean().Should().BeTrue();
        revisions[1].GetProperty("compactedBaseline").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback/plan")]
    public async Task RollbackPlan_ForTemporalLayer_ReportsState()
    {
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 4 };

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/rollback/plan",
            new { checkpoint = new { kind = "generation", generation = 5 } });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var root = (await ReadJsonAsync(response)).RootElement;
        root.GetProperty("state").GetString().Should().Be("Supported");
        root.GetProperty("affectedFeatureCount").GetInt32().Should().Be(4);
        root.GetProperty("requiresApproval").GetBoolean().Should().BeTrue();
        root.GetProperty("targetCheckpoint").GetProperty("generation").GetInt64().Should().Be(5);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_WithoutApproval_ReturnsConflict()
    {
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 4 };

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/rollback",
            new { checkpoint = new { kind = "generation", generation = 5 }, approved = false });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_Approved_SubmitsJobThroughRunner()
    {
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 4 };

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/rollback",
            new { checkpoint = new { kind = "generation", generation = 5 }, approved = true, reason = "bad import" });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var root = (await ReadJsonAsync(response)).RootElement;
        root.GetProperty("jobId").GetString().Should().Be("fake-job-1");
        root.GetProperty("status").GetString().Should().Be("Queued");
        root.GetProperty("statusUrl").GetString().Should().Be("/api/v1/admin/operations/fake-job-1");
        response.Headers.Location!.OriginalString.Should().Be("/api/v1/admin/operations/fake-job-1");
        _rollbackRunner.SubmittedTargetGeneration.Should().Be(5);
        _rollbackRunner.SubmittedReason.Should().Be("bad import");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_ApprovedWhenGenerationAdvancedSincePlan_ReturnsConflictWithoutSubmitting()
    {
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 3 };

        var planResponse = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/rollback/plan",
            new { checkpoint = new { kind = "generation", generation = 5 } });
        planResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var reviewedGeneration = (await ReadJsonAsync(planResponse)).RootElement.GetProperty("currentGeneration").GetInt64();
        reviewedGeneration.Should().Be(20);

        _changeTracker.CurrentGeneration = 220;

        var executeResponse = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/rollback",
            new
            {
                checkpoint = new { kind = "generation", generation = 5 },
                approved = true,
                expectedGeneration = reviewedGeneration,
                reason = "stale review"
            });

        executeResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _rollbackRunner.SubmittedTargetGeneration.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_ApprovedWithoutExpectedGeneration_ReturnsBadRequestWithoutSubmitting()
    {
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 3 };

        var executeResponse = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/rollback",
            new { checkpoint = new { kind = "generation", generation = 5 }, approved = true, reason = "missing generation" });

        executeResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _rollbackRunner.SubmittedTargetGeneration.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public Task Rollback_WhenAFeatureHasNoStoredImage_IsBlockedAndNotSubmitted()
        => AssertRollbackIsBlockedAsync(
            TemporalLayerId,
            new TemporalRollbackScope { DifferingFeatures = 1, FeaturesWithoutImage = 1 },
            "snapshot-unavailable");

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public Task Rollback_WhenADeletedFeatureHadAttachments_IsBlockedAndNotSubmitted()
        => AssertRollbackIsBlockedAsync(
            AttachmentLayerId,
            new TemporalRollbackScope { DifferingFeatures = 1, DeletedFeatures = 1 },
            "attachments-unavailable");

    private async Task AssertRollbackIsBlockedAsync(int layerId, TemporalRollbackScope scope, string expectedFinding)
    {
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = scope;
        var route = $"/api/v1/temporal/services/{ServiceId}/layers/{layerId}/rollback";
        var body = new { checkpoint = new { kind = "generation", generation = 5 }, approved = true };

        var plan = (await ReadJsonAsync(await _client.PostAsJsonAsync($"{route}/plan", body))).RootElement;
        var execute = await _client.PostAsJsonAsync(route, body);

        plan.GetProperty("state").GetString().Should().Be("Blocked");
        plan.GetRawText().Should().Contain(expectedFinding);
        execute.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _rollbackRunner.SubmittedTargetGeneration.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_ForLayerPublishedOverASourceTable_IsRefusedAndNotAdvertised()
    {
        _changeTracker.CurrentGeneration = 20;
        var layer = $"/api/v1/temporal/services/{ServiceId}/layers/{SourceBackedLayerId}";

        var execute = await _client.PostAsJsonAsync(
            $"{layer}/rollback",
            new { checkpoint = new { kind = "generation", generation = 5 }, approved = true });
        var capability = (await ReadJsonAsync(await _client.GetAsync($"{layer}/capabilities"))).RootElement;

        execute.StatusCode.Should().Be(HttpStatusCode.Conflict);
        capability.GetProperty("deferred").GetProperty("supportsRollback").GetBoolean().Should().BeFalse();
        capability.GetProperty("supportsHistory").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public void RollbackExecution_ResolvesFromTheApplicationServices()
    {
        using var scope = _fixture.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<Honua.Core.Features.Temporal.Services.TemporalRollbackExecution>()
            .Should().NotBeNull();
    }

    [IntegrationTheory]
    [InlineData("rollback/plan")]
    [InlineData("rollback")]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_ToCheckpointOlderThanRetainedHistory_ReturnsBadRequest(string action)
    {
        _changeTracker.CurrentGeneration = 20;
        _changeTracker.CompactedThroughGeneration = 6;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 4 };

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/{action}",
            new { checkpoint = new { kind = "generation", generation = 5 }, approved = true });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("retained");
        _rollbackRunner.SubmittedTargetGeneration.Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData("rollback/plan")]
    [InlineData("rollback")]
    [Endpoint("POST /api/v1/temporal/services/{serviceId}/layers/{layerId}/rollback")]
    public async Task Rollback_ThroughAFilteredLayer_IsRefused(string action)
    {
        var graph = BuildTemporalGraph();
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(graph with
        {
            Publications = [.. graph.Publications.Select(static layer => layer.LayerIndex == TemporalLayerId
                ? layer with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "name = 'shown'" } }
                : layer)],
        });
        _changeTracker.CurrentGeneration = 20;
        _store.RollbackScope = new TemporalRollbackScope { DifferingFeatures = 4 };

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/{action}",
            new { checkpoint = new { kind = "generation", generation = 5 }, approved = true });

        response.IsSuccessStatusCode.Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().Contain("has a filter");
        _rollbackRunner.SubmittedTargetGeneration.Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData(5, HttpStatusCode.BadRequest)]
    [InlineData(6, HttpStatusCode.OK)]
    [Endpoint("GET /api/v1/temporal/services/{serviceId}/layers/{layerId}/diff")]
    public async Task Diff_FromCheckpoint_RequiresRetainedHistory(long from, HttpStatusCode expected)
    {
        _changeTracker.CurrentGeneration = 20;
        _changeTracker.CompactedThroughGeneration = 6;

        var response = await _client.GetAsync(
            $"/api/v1/temporal/services/{ServiceId}/layers/{TemporalLayerId}/diff?from={from}&to=20");

        response.StatusCode.Should().Be(expected);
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

        AddTemporalLayer(builder, new TemporalLayer(TemporalLayerId));
        AddTemporalLayer(builder, new TemporalLayer(AttachmentLayerId) { Annotations = new Dictionary<string, string> { ["honua.io/attachments"] = "true" } });
        AddTemporalLayer(builder, new TemporalLayer(SourceBackedLayerId) { SourceBacked = true });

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

    private static void AddTemporalLayer(TestMetadataV2GraphBuilder builder, TemporalLayer layer)
    {
        var (layerId, annotations, sourceBacked) = (layer.LayerId, layer.Annotations, layer.SourceBacked);
        var options = new Dictionary<string, JsonElement>
        {
            ["temporalColumn"] = JsonSerializer.SerializeToElement("valid_from"),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(sourceBacked ? "true" : "false")
        };
        builder
            .AddResource($"res-{layerId}", $"layer-{layerId}", annotations: annotations)
            .AddStorageBinding($"binding-{layerId}", $"res-{layerId}", $"temporal_features_{layerId}", storageLayerId: layerId, options: options)
            .AddPublication(
                id: $"pub-{layerId}",
                serviceId: ServiceId,
                resourceId: $"res-{layerId}",
                layerIndex: layerId,
                serviceLocalId: layerId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed record TemporalLayer(int LayerId)
    {
        public IReadOnlyDictionary<string, string>? Annotations { get; init; }

        public bool SourceBacked { get; init; }
    }

    private sealed class FakeChangeTracker : IChangeTracker
    {
        public long CurrentGeneration { get; set; }

        public long CompactedThroughGeneration { get; set; }

        public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CurrentGeneration);

        public Task<long> GetCompactedThroughGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CompactedThroughGeneration);

        public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
            long sinceGeneration,
            int[] layerIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FeatureChange>>(Array.Empty<FeatureChange>());
    }

    private sealed class FakeTemporalHistoryStore : ITemporalHistoryStore
    {
        public IReadOnlyList<TemporalChangeRecord> WindowRows { get; set; } = Array.Empty<TemporalChangeRecord>();

        public IReadOnlyList<TemporalChangeRecord> FeatureRevisions { get; set; } = Array.Empty<TemporalChangeRecord>();

        public int ChangedCount { get; set; }

        public IReadOnlyList<TemporalUpdateImages> UpdateImages { get; set; } = Array.Empty<TemporalUpdateImages>();

        public Task<IReadOnlyList<TemporalUpdateImages>> GetUpdateImagesAsync(
            TemporalUpdateImageQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TemporalUpdateImages>>(UpdateImages.Where(images => query.ObjectIds.Contains(images.ObjectId)).ToArray());

        public Task<IReadOnlyList<TemporalChangeRecord>> GetFeatureRevisionsAsync(
            TemporalFeatureRevisionQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TemporalChangeRecord>>(FeatureRevisions
                .Where(row => row.Generation > query.AfterGeneration && row.Generation <= query.ThroughGeneration)
                .OrderBy(row => row.Generation)
                .Take(query.Limit)
                .ToArray());

        public Task<IReadOnlyList<TemporalChangeRecord>> GetChangesInWindowAsync(
            int storageLayerId, long fromGeneration, long toGeneration, long afterObjectId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult(WindowRows);

        public Task<int> CountChangedFeaturesAsync(
            int storageLayerId, long fromGeneration, long toGeneration, CancellationToken cancellationToken = default)
            => Task.FromResult(ChangedCount);

        public TemporalRollbackScope RollbackScope { get; set; } = TemporalRollbackScope.Empty;

        public Task<TemporalRollbackScope> MeasureRollbackAsync(
            TemporalGenerationWindow window, CancellationToken cancellationToken = default)
            => Task.FromResult(RollbackScope);

        public Task<IReadOnlyList<TemporalRollbackFeature>> GetRollbackFeaturesAsync(
            TemporalGenerationWindow window, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TemporalRollbackFeature>>(Array.Empty<TemporalRollbackFeature>());

        public Task<long?> ResolveCheckpointGenerationAsync(
            int storageLayerId, TemporalCheckpointKind kind, string value, long upperBoundGeneration, CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);
    }

    private sealed class FakeRollbackRunner : ITemporalRollbackRunner
    {
        public long SubmittedTargetGeneration { get; private set; }

        public string? SubmittedReason { get; private set; }

        public Task<TemporalRollbackJobHandle> SubmitRollbackAsync(
            TemporalRollbackSubmission submission, CancellationToken cancellationToken = default)
        {
            SubmittedTargetGeneration = submission.Target.Generation;
            SubmittedReason = submission.Reason;
            return Task.FromResult(new TemporalRollbackJobHandle(
                JobId: "fake-job-1",
                ServiceId: submission.ServiceId,
                LayerId: submission.LayerId,
                TargetCheckpoint: submission.Target,
                Status: "Queued"));
        }
    }
}
