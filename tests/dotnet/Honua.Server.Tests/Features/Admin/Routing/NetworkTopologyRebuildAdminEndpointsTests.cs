// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Providers;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Routing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin.Routing;

// Durable shadow-topology rebuild admin endpoints and their fencing and reconciler behaviour:
// submission fencing (dirty-only, stale row version), an end-to-end shadow-topology build that
// drives the registered job executor directly instead of the hosted worker loop, fencing-token
// rejection of a stale writer, and reconciler handling of an expired lease.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.OperationsProgress)]
public class NetworkTopologyRebuildAdminEndpointsTests
    : IClassFixture<NetworkTopologyRebuildAdminEndpointsTests.SharedApplication>, IAsyncLifetime
{
    private const string AdminPassword = "netrebuild-admin-key";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public NetworkTopologyRebuildAdminEndpointsTests(SharedApplication application)
    {
        _fixture = application.Fixture;
    }

    public Task InitializeAsync()
    {
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        return Task.CompletedTask;
    }

    public sealed class SharedApplication() : NetworkJobApplication(AdminPassword);

    private static string NewId(string suffix) =>
        $"ntr-{suffix}-{Guid.NewGuid():N}".Substring(0, 24).ToLowerInvariant();

    private async Task<string> RegisterDatasetAsync(string suffix, int srid = 4326)
    {
        var id = NewId(suffix);
        var tables = await RoutableNetworkTables.CreateAsync(_fixture, id, srid);
        var request = new
        {
            Id = id,
            Name = $"Rebuild test {id}",
            tables.EdgeTable,
            tables.VertexTable,
            Srid = srid,
            Status = "active",
        };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return id;
    }

    private async Task<(long Generation, long RowVersion)> AllocateDraftAsync(string datasetId)
    {
        var response = await _client.PostAsync($"/api/v1/admin/network-datasets/{datasetId}/generations", content: null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (doc.RootElement.GetProperty("generation").GetInt64(), doc.RootElement.GetProperty("rowVersion").GetInt64());
    }

    private sealed record DraftEdge(string EdgeId, string SourceVertexId = "v1", string TargetVertexId = "v2")
    {
        public int Srid { get; init; } = 4326;

        public string GeometryGeoJson { get; } = """{"type":"LineString","coordinates":[[0,0],[1,1]]}""";

        public Dictionary<string, string?> Attributes { get; } = new() { ["cost"] = "1.5" };
    }

    private sealed record DraftGeneration(string DatasetId, long Generation, long RowVersion);

    private Task<long> MakeGenerationDirtyAsync(string datasetId, long generation, long rowVersion)
        => StageEdgeAsync(new DraftGeneration(datasetId, generation, rowVersion), new DraftEdge($"e-{Guid.NewGuid():N}"));

    private async Task<long> StageEdgeAsync(DraftGeneration draft, DraftEdge edge)
    {
        var body = new { AddEdges = new[] { edge } };
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{draft.DatasetId}/generations/{draft.Generation}/edits")
        {
            Content = JsonContent.Create(body, options: _jsonOptions),
        };
        message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        message.Headers.Add("If-Match", $"\"{draft.RowVersion}\"");
        var response = await _client.SendAsync(message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("rowVersion").GetInt64();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild")]
    public async Task SubmitRebuild_DirtyGeneration_TransitionsToBuildingAndReturns202()
    {
        var datasetId = await RegisterDatasetAsync("submit");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);
        var dirtyRowVersion = await MakeGenerationDirtyAsync(datasetId, generation, rowVersion);

        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        message.Headers.Add("If-Match", $"\"{dirtyRowVersion}\"");
        var response = await _client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<NetworkTopologyRebuildSubmissionDto>(_jsonOptions);
        Assert.NotNull(dto);
        Assert.Equal(generation, dto!.Generation);
        Assert.Equal(1, dto.Attempt);
        var statusUrl = $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild/1";
        Assert.Equal(statusUrl, dto.StatusUrl);
        Assert.Equal(statusUrl, response.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync(statusUrl)).StatusCode);

        var generations = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/generations");
        using var doc = JsonDocument.Parse(await generations.Content.ReadAsStringAsync());
        var current = doc.RootElement.EnumerateArray().Single(g => g.GetProperty("generation").GetInt64() == generation);
        Assert.Equal("building", current.GetProperty("state").GetString());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild")]
    public async Task SubmitRebuild_GenerationNotDirty_Returns409()
    {
        var datasetId = await RegisterDatasetAsync("notdirty");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);

        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        message.Headers.Add("If-Match", $"\"{rowVersion}\"");
        var response = await _client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild")]
    public async Task SubmitRebuild_StaleRowVersion_Returns409()
    {
        var datasetId = await RegisterDatasetAsync("stalerv");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);
        await MakeGenerationDirtyAsync(datasetId, generation, rowVersion);

        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        message.Headers.Add("If-Match", $"\"{rowVersion}\""); // stale: pre-edit row version
        var response = await _client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild")]
    public async Task SubmitRebuild_SecondActiveAttempt_Returns409()
    {
        var datasetId = await RegisterDatasetAsync("dupattempt");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);
        var dirtyRowVersion = await MakeGenerationDirtyAsync(datasetId, generation, rowVersion);

        using var first = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        first.Headers.Add("If-Match", $"\"{dirtyRowVersion}\"");
        var firstResponse = await _client.SendAsync(first);
        Assert.Equal(HttpStatusCode.Accepted, firstResponse.StatusCode);

        // The generation is now 'building', so a second submission is rejected both by the
        // generation-state fence and the active-attempt uniqueness constraint.
        using var second = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        second.Headers.Add("If-Match", $"\"{dirtyRowVersion}\"");
        var secondResponse = await _client.SendAsync(second);
        Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild/{attempt}")]
    public async Task GetRebuildAttempt_Missing_Returns404()
    {
        var datasetId = await RegisterDatasetAsync("missingattempt");
        var (generation, _) = await AllocateDraftAsync(datasetId);

        var response = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild/1");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/edits")]
    [InlineData(4326, 2)]
    [InlineData(3857, 0)]
    public async Task Rebuild_NetworkCoordinateSystem_DecidesWhetherGeographyIndexesAreBuilt(int srid, int expectedGeographyIndexes)
    {
        var datasetId = await RegisterDatasetAsync("srid", srid);
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);
        await StageEdgeAsync(new DraftGeneration(datasetId, generation, rowVersion), new DraftEdge("e1") { Srid = srid });
        await using var scope = _fixture.Services.CreateAsyncScope();
        var builder = scope.ServiceProvider.GetRequiredService<NetworkTopologyShadowTopologyBuilder>();

        var topology = await builder.BuildAsync(datasetId, generation, attempt: 1);

        Assert.Equal(1, topology.EdgeCount);
        Assert.Equal(2, topology.VertexCount);
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM pg_index
            WHERE indrelid IN (@edges::regclass, @vertices::regclass)
              AND pg_get_indexdef(indexrelid) LIKE '%geography%';
            """;
        command.Parameters.AddWithValue("edges", topology.EdgeTable);
        command.Parameters.AddWithValue("vertices", topology.VertexTable);
        Assert.Equal((long)expectedGeographyIndexes, await command.ExecuteScalarAsync());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild/{attempt}")]
    public async Task Rebuild_EndToEnd_BuildsShadowTopologyAndCompletesGeneration()
    {
        var datasetId = await RegisterDatasetAsync("e2e");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);

        var addEdgesBody = new
        {
            AddEdges = new[] { new DraftEdge("e1", "v1", "v2"), new DraftEdge("e2", "v2", "v3") },
        };
        using var editMessage = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/edits")
        {
            Content = JsonContent.Create(addEdgesBody, options: _jsonOptions),
        };
        editMessage.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        editMessage.Headers.Add("If-Match", $"\"{rowVersion}\"");
        var editResponse = await _client.SendAsync(editMessage);
        Assert.Equal(HttpStatusCode.OK, editResponse.StatusCode);
        using var editDoc = JsonDocument.Parse(await editResponse.Content.ReadAsStringAsync());
        var dirtyRowVersion = editDoc.RootElement.GetProperty("rowVersion").GetInt64();

        using var submitMessage = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        submitMessage.Headers.Add("If-Match", $"\"{dirtyRowVersion}\"");
        var submitResponse = await _client.SendAsync(submitMessage);
        Assert.Equal(HttpStatusCode.Accepted, submitResponse.StatusCode);
        var submission = await submitResponse.Content.ReadFromJsonAsync<NetworkTopologyRebuildSubmissionDto>(_jsonOptions);
        Assert.NotNull(submission);

        // Drive the registered executor directly rather than depending on the hosted
        // background worker loop, for a fast and deterministic test (mirrors how
        // ConsoleJobEndpointsTests exercises services directly).
        var jobStore = _fixture.Services.GetRequiredService<IExecutionJobStore>();
        var job = await jobStore.GetAsync(submission!.OperationId);
        Assert.NotNull(job);

        var executor = _fixture.Services.GetServices<IJobExecutor>().Single(e => e.Kind == ExecutionJobKind.NetworkTopologyRebuild);
        var result = await executor.ExecuteAsync(job!, new NoOpJobExecutionContext(submission.OperationId), CancellationToken.None);
        Assert.Equal(ExecutionJobStatus.Succeeded, result.Status);

        var attemptResponse = await _client.GetAsync(
            $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild/{submission.Attempt}");
        Assert.Equal(HttpStatusCode.OK, attemptResponse.StatusCode);
        var attemptDto = await attemptResponse.Content.ReadFromJsonAsync<NetworkTopologyRebuildAttemptDto>(_jsonOptions);
        Assert.NotNull(attemptDto);
        Assert.Equal("ready", attemptDto!.State);
        Assert.NotNull(attemptDto.EvidenceDigest);
        Assert.Equal(5, attemptDto.Checkpoints.Length);
        Assert.All(attemptDto.Checkpoints, c => Assert.Equal("completed", c.Status));

        var generationsResponse = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/generations");
        using var generationsDoc = JsonDocument.Parse(await generationsResponse.Content.ReadAsStringAsync());
        var current = generationsDoc.RootElement.EnumerateArray().Single(g => g.GetProperty("generation").GetInt64() == generation);
        Assert.Equal("ready", current.GetProperty("state").GetString());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild")]
    public async Task Rebuild_StaleFencingToken_RejectsCheckpointWrite()
    {
        var datasetId = await RegisterDatasetAsync("fencing");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);
        var dirtyRowVersion = await MakeGenerationDirtyAsync(datasetId, generation, rowVersion);

        using var submitMessage = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        submitMessage.Headers.Add("If-Match", $"\"{dirtyRowVersion}\"");
        var submitResponse = await _client.SendAsync(submitMessage);
        Assert.Equal(HttpStatusCode.Accepted, submitResponse.StatusCode);
        var submission = await submitResponse.Content.ReadFromJsonAsync<NetworkTopologyRebuildSubmissionDto>(_jsonOptions);

        var rebuildStore = _fixture.Services.GetRequiredService<INetworkTopologyRebuildStore>();

        // A genuine owner acquires the lease first (fencing token becomes 1).
        var leased = await rebuildStore.TryAcquireOrTakeoverLeaseAsync(
            datasetId, generation, submission!.Attempt, "owner-a", TimeSpan.FromMinutes(1));
        Assert.NotNull(leased);
        Assert.Equal(1, leased!.FencingToken);

        // A stale writer presenting an old (never-issued) token must be rejected.
        var staleWrite = await rebuildStore.TryWriteCheckpointAsync(
            datasetId, generation, submission.Attempt, fencingToken: 0,
            Honua.Routing.Features.Routing.Domain.NetworkTopologyRebuildStage.Build,
            Honua.Routing.Features.Routing.Domain.NetworkTopologyRebuildCheckpointStatus.Completed,
            detail: null);
        Assert.False(staleWrite);

        // The genuine owner's token succeeds.
        var validWrite = await rebuildStore.TryWriteCheckpointAsync(
            datasetId, generation, submission.Attempt, fencingToken: leased.FencingToken,
            Honua.Routing.Features.Routing.Domain.NetworkTopologyRebuildStage.Build,
            Honua.Routing.Features.Routing.Domain.NetworkTopologyRebuildCheckpointStatus.Completed,
            detail: null);
        Assert.True(validWrite);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/generations/{generation}/rebuild")]
    public async Task Reconciler_ExpiredLease_OrphansAttemptAndCleansUpArtifacts()
    {
        var datasetId = await RegisterDatasetAsync("reconcile");
        var (generation, rowVersion) = await AllocateDraftAsync(datasetId);
        var dirtyRowVersion = await MakeGenerationDirtyAsync(datasetId, generation, rowVersion);

        using var submitMessage = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        submitMessage.Headers.Add("If-Match", $"\"{dirtyRowVersion}\"");
        var submitResponse = await _client.SendAsync(submitMessage);
        var submission = await submitResponse.Content.ReadFromJsonAsync<NetworkTopologyRebuildSubmissionDto>(_jsonOptions);
        var rebuildStore = _fixture.Services.GetRequiredService<INetworkTopologyRebuildStore>();
        // Acquire and immediately expire the lease (simulate a crashed worker).
        await rebuildStore.TryAcquireOrTakeoverLeaseAsync(
            datasetId, generation, submission!.Attempt, "crashed-owner", TimeSpan.FromMilliseconds(1));
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        // Fail the underlying job so the reconciler classifies this attempt as orphaned rather
        // than eligible for takeover.
        var jobStore = _fixture.Services.GetRequiredService<IExecutionJobStore>();
        var job = await jobStore.GetAsync(submission.OperationId);
        Assert.NotNull(job);
        await jobStore.TrySetAsync(job! with { Status = ExecutionJobStatus.Failed, ErrorMessage = "test-injected" });

        var reconciler = new NetworkTopologyRebuildReconciler(rebuildStore, jobStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<NetworkTopologyRebuildReconciler>.Instance);
        var adopted = await reconciler.ReconcileAsync();
        Assert.True(adopted >= 1);

        var attempt = await rebuildStore.GetAttemptAsync(datasetId, generation, submission.Attempt);
        Assert.NotNull(attempt);
        Assert.Equal(Honua.Routing.Features.Routing.Domain.NetworkTopologyRebuildAttemptState.Failed, attempt!.State);
        Assert.Equal("routing.topology.rebuild_orphaned", attempt.FailureCode);
        await AssertRecoveredDirtyAndEditableAsync(datasetId, generation);
    }

    private async Task AssertRecoveredDirtyAndEditableAsync(string datasetId, long generation)
    {
        var generationsResponse = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/generations");
        var generations = await generationsResponse.Content.ReadFromJsonAsync<NetworkTopologyGenerationDto[]>(_jsonOptions);
        var reread = Assert.Single(generations!, g => g.Generation == generation);
        Assert.Equal("dirty", reread.State);
        Assert.Null(reread.FailureCode);

        // The recovered generation must accept corrective edits without re-entering earlier work.
        await MakeGenerationDirtyAsync(datasetId, generation, reread.RowVersion);
    }

    private sealed class NoOpJobExecutionContext(string operationId) : IJobExecutionContext
    {
        public string OperationId { get; } = operationId;

        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
