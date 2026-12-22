// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Admin.Routing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin.Routing;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.OperationsProgress)]
public class NetworkTopologyPromotionAdminEndpointsTests
    : IClassFixture<NetworkTopologyPromotionAdminEndpointsTests.SharedApplication>, IAsyncLifetime
{
    private const string AdminPassword = "netpromote-admin-key";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public NetworkTopologyPromotionAdminEndpointsTests(SharedApplication application)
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
        $"ntp-{suffix}-{Guid.NewGuid():N}".Substring(0, 24).ToLowerInvariant();

    private async Task<string> RegisterDatasetAsync(string suffix, int edgeCount = 0)
    {
        var id = NewId(suffix);
        var tables = await RoutableNetworkTables.CreateAsync(_fixture, id);
        await tables.AddOneWayChainAsync(_fixture, edgeCount);
        var request = new
        {
            Id = id,
            Name = $"Promotion test {id}",
            tables.EdgeTable,
            tables.VertexTable,
            Srid = 4326,
            Status = "active",
        };
        var response = await _client.PostAsJsonAsync("/api/v1/admin/network-datasets", request, _jsonOptions);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return id;
    }

    private static EdgeEditDto EdgeDto(string edgeId) => EdgeDto(edgeId, ("v1", "v2"), cost: "1.5");

    private static EdgeEditDto EdgeDto(string edgeId, (string Source, string Target) vertices, string cost) => new()
    {
        EdgeId = edgeId,
        SourceVertexId = vertices.Source,
        TargetVertexId = vertices.Target,
        GeometryGeoJson = """{"type":"LineString","coordinates":[[0,0],[1,1]]}""",
        Srid = 4326,
        Attributes = new Dictionary<string, string?> { ["cost"] = cost },
    };

    private sealed record EdgeEditDto
    {
        public required string EdgeId { get; init; }

        public required string SourceVertexId { get; init; }

        public required string TargetVertexId { get; init; }

        public required string GeometryGeoJson { get; init; }

        public required int Srid { get; init; }

        public required IReadOnlyDictionary<string, string?> Attributes { get; init; }
    }

    private sealed record DraftGeneration(string DatasetId, long Generation, long RowVersion);

    private Task<long> BuildReadyGenerationAsync(string datasetId)
        => BuildReadyGenerationAsync(datasetId, new { AddEdges = new[] { EdgeDto($"e-{Guid.NewGuid():N}") } });

    // Drives a new draft generation through allocate, each edit batch in order, submit rebuild
    // and the registered executor (not the hosted worker loop) until it is ready for promotion.
    private async Task<long> BuildReadyGenerationAsync(string datasetId, params object[] editBatches)
    {
        var allocateResponse = await _client.PostAsync($"/api/v1/admin/network-datasets/{datasetId}/generations", content: null);
        Assert.Equal(HttpStatusCode.Created, allocateResponse.StatusCode);
        using var allocateDoc = JsonDocument.Parse(await allocateResponse.Content.ReadAsStringAsync());
        var draft = new DraftGeneration(
            datasetId,
            allocateDoc.RootElement.GetProperty("generation").GetInt64(),
            allocateDoc.RootElement.GetProperty("rowVersion").GetInt64());

        foreach (var edits in editBatches)
        {
            draft = await ApplyEditBatchAsync(draft, edits);
        }

        var generation = draft.Generation;
        using var submitMessage = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/generations/{generation}/rebuild");
        submitMessage.Headers.Add("If-Match", $"\"{draft.RowVersion}\"");
        var submitResponse = await _client.SendAsync(submitMessage);
        Assert.Equal(HttpStatusCode.Accepted, submitResponse.StatusCode);
        var submission = await submitResponse.Content.ReadFromJsonAsync<NetworkTopologyRebuildSubmissionDto>(_jsonOptions);
        Assert.NotNull(submission);

        var jobStore = _fixture.Services.GetRequiredService<IExecutionJobStore>();
        var job = await jobStore.GetAsync(submission!.OperationId);
        Assert.NotNull(job);
        var executor = _fixture.Services.GetServices<IJobExecutor>().Single(e => e.Kind == ExecutionJobKind.NetworkTopologyRebuild);
        var result = await executor.ExecuteAsync(job!, new NoOpJobExecutionContext(submission.OperationId), CancellationToken.None);
        Assert.Equal(ExecutionJobStatus.Succeeded, result.Status);

        return generation;
    }

    private async Task<DraftGeneration> ApplyEditBatchAsync(DraftGeneration draft, object edits)
    {
        using var editMessage = new HttpRequestMessage(
            HttpMethod.Post, $"/api/v1/admin/network-datasets/{draft.DatasetId}/generations/{draft.Generation}/edits")
        {
            Content = JsonContent.Create(edits, options: _jsonOptions),
        };
        editMessage.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        editMessage.Headers.Add("If-Match", $"\"{draft.RowVersion}\"");
        var editResponse = await _client.SendAsync(editMessage);
        Assert.Equal(HttpStatusCode.OK, editResponse.StatusCode);
        using var editDoc = JsonDocument.Parse(await editResponse.Content.ReadAsStringAsync());
        return draft with { RowVersion = editDoc.RootElement.GetProperty("rowVersion").GetInt64() };
    }

    private async Task<(long ActiveGeneration, long ActiveRowVersion)> GetActiveGenerationAsync(string datasetId)
    {
        var response = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/generations");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var active = doc.RootElement.EnumerateArray().Single(g => g.GetProperty("state").GetString() == "active");
        return (active.GetProperty("generation").GetInt64(), active.GetProperty("rowVersion").GetInt64());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_ReadyCandidate_ActivatesAndRetiresOld()
    {
        var datasetId = await RegisterDatasetAsync("promote");
        var candidate = await BuildReadyGenerationAsync(datasetId);
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = candidate, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion, Reason = "test" },
                options: _jsonOptions),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<NetworkTopologyPromotionDto>(_jsonOptions);
        Assert.NotNull(dto);
        Assert.Equal("promote", dto!.Kind);
        Assert.Equal(candidate, dto.ToGeneration);
        Assert.Equal(activeGeneration, dto.FromGeneration);
        Assert.NotNull(dto.EvidenceDigest);

        var generationsResponse = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/generations");
        using var doc = JsonDocument.Parse(await generationsResponse.Content.ReadAsStringAsync());
        var newActive = doc.RootElement.EnumerateArray().Single(g => g.GetProperty("generation").GetInt64() == candidate);
        Assert.Equal("active", newActive.GetProperty("state").GetString());
        var oldActive = doc.RootElement.EnumerateArray().Single(g => g.GetProperty("generation").GetInt64() == activeGeneration);
        Assert.Equal("retired", oldActive.GetProperty("state").GetString());

        // The registry mapping must reflect the candidate's own shadow tables so
        // INetworkDatasetResolver resolves the new snapshot on its next read.
        var datasetResponse = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}");
        using var datasetDoc = JsonDocument.Parse(await datasetResponse.Content.ReadAsStringAsync());
        Assert.Equal(newActive.GetProperty("generation").GetInt64(), candidate);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_SuccessiveEditedGenerations_KeepEveryUneditedEdge()
    {
        var datasetId = await RegisterDatasetAsync("keepedges", edgeCount: 4);

        var expandedCandidate = await BuildReadyGenerationAsync(
            datasetId, new { AddEdges = new[] { EdgeDto("bypass", ("1", "4"), cost: "9") } });
        Assert.Equal(["bypass"], await ReadStagedEdgeIdsAsync(datasetId, expandedCandidate));
        await PromoteActiveToAsync(datasetId, expandedCandidate);

        Assert.Equal(
            ["1: 1->2 cost 1/-1", "2: 2->3 cost 2/-1", "3: 3->4 cost 3/-1", "4: 4->5 cost 4/-1", "bypass: 1->4 cost 9/-1"],
            await ReadActiveEdgesAsync(datasetId));

        var revisedCandidate = await BuildReadyGenerationAsync(datasetId, new
        {
            UpdateEdges = new[] { EdgeDto("2", ("2", "3"), cost: "20") },
            DeleteEdgeIds = new[] { "4" },
        });
        await PromoteActiveToAsync(datasetId, revisedCandidate);

        Assert.Equal(
            ["1: 1->2 cost 1/-1", "2: 2->3 cost 20/-1", "3: 3->4 cost 3/-1", "bypass: 1->4 cost 9/-1"],
            await ReadActiveEdgesAsync(datasetId));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_EdgesAddedBesideOffsetVertex_MovesNoExistingVertexAndEndsAtTheLastPart()
    {
        var datasetId = await RegisterDatasetAsync("vertices", edgeCount: 2);
        await RoutableNetworkTables.ForDataset(datasetId).MoveVertexAsync(_fixture, vertexId: 2, "POINT(2 0.5)");

        var candidate = await BuildReadyGenerationAsync(datasetId, new
        {
            AddEdges = new[]
            {
                EdgeDto("ferry", ("2", "island"), cost: "9") with
                {
                    GeometryGeoJson = """{"type":"MultiLineString","coordinates":[[[2,0],[3,3]],[[4,4],[5,5]]]}""",
                },
            },
        });
        await PromoteActiveToAsync(datasetId, candidate);

        Assert.Equal(
            ["1: POINT(1 0)", "2: POINT(2 0.5)", "3: POINT(3 0)", "island: POINT(5 5)"],
            await ReadActiveVerticesAsync(datasetId));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_ExistingEdgesDeletedAddedAndDeletedAgain_KeepOnlyTheLastEdit()
    {
        var datasetId = await RegisterDatasetAsync("readd", edgeCount: 3);

        var candidate = await BuildReadyGenerationAsync(
            datasetId,
            new { DeleteEdgeIds = new[] { "1", "2" } },
            new { AddEdges = new[] { EdgeDto("1", ("2", "1"), cost: "7"), EdgeDto("2", ("3", "2"), cost: "8") } },
            new { DeleteEdgeIds = new[] { "2" } });
        await PromoteActiveToAsync(datasetId, candidate);

        Assert.Equal(["1: 2->1 cost 7/-1", "3: 3->4 cost 3/-1"], await ReadActiveEdgesAsync(datasetId));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_UneditedEdgesWithNullCosts_KeepThoseDirectionsClosed()
    {
        var datasetId = await RegisterDatasetAsync("nullcost", edgeCount: 2);
        var sourceTables = RoutableNetworkTables.ForDataset(datasetId);
        await sourceTables.ClearCostAsync(_fixture, edgeGid: 1, "reverse_cost");
        await sourceTables.ClearCostAsync(_fixture, edgeGid: 2, "cost");

        var candidate = await BuildReadyGenerationAsync(
            datasetId, new { AddEdges = new[] { EdgeDto("bypass", ("1", "3"), cost: "9") } });
        await PromoteActiveToAsync(datasetId, candidate);

        Assert.Equal(
            ["1: 1->2 cost 1/-1", "2: 2->3 cost -1/-1", "bypass: 1->3 cost 9/-1"],
            await ReadActiveEdgesAsync(datasetId));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_StagedEdgeWithoutReverseCost_KeepsTheReverseDirectionClosed()
    {
        var datasetId = await RegisterDatasetAsync("reverse", edgeCount: 1);

        var candidate = await BuildReadyGenerationAsync(datasetId, new
        {
            AddEdges = new[]
            {
                EdgeDto("no-reverse", ("2", "1"), cost: "4"),
                EdgeDto("two-way", ("2", "1"), cost: "4") with
                {
                    Attributes = new Dictionary<string, string?> { ["cost"] = "4", ["reverse_cost"] = "5" },
                },
            },
        });
        await PromoteActiveToAsync(datasetId, candidate);

        Assert.Equal(
            ["1: 1->2 cost 1/-1", "no-reverse: 2->1 cost 4/-1", "two-way: 2->1 cost 4/5"],
            await ReadActiveEdgesAsync(datasetId));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_SuccessiveEditedGenerations_KeepEveryUneditedTurnRestriction()
    {
        var datasetId = await RegisterDatasetAsync("keepturns", edgeCount: 3);

        var restrictedCandidate = await BuildReadyGenerationAsync(datasetId, new
        {
            AddRestrictions = new[]
            {
                PenaltyDto("turn-a", ("1", "2", "2"), penalty: 5),
                PenaltyDto("turn-b", ("2", "3", "3"), penalty: 6),
            },
        });
        await PromoteActiveToAsync(datasetId, restrictedCandidate);

        var revisedCandidate = await BuildReadyGenerationAsync(datasetId, new
        {
            UpdateRestrictions = new[] { PenaltyDto("turn-a", ("1", "2", "2"), penalty: 50) },
        });

        Assert.Equal(
            ["turn-a: 1 via 2 to 2 penalty 50", "turn-b: 2 via 3 to 3 penalty 6"],
            await ReadStagedRestrictionsAsync(datasetId, revisedCandidate));
    }

    private static object PenaltyDto(
        string restrictionId, (string FromEdge, string ViaVertex, string ToEdge) turn, double penalty)
        => new
        {
            RestrictionId = restrictionId,
            FromEdgeId = turn.FromEdge,
            ViaVertexId = turn.ViaVertex,
            ToEdgeId = turn.ToEdge,
            Kind = "penalty",
            Penalty = penalty,
        };

    private async Task PromoteActiveToAsync(string datasetId, long candidate)
    {
        using var response = await RequestPromotionOverActiveAsync(datasetId, candidate);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<HttpResponseMessage> RequestPromotionOverActiveAsync(string datasetId, long candidate)
    {
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = candidate, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
                options: _jsonOptions),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await _client.SendAsync(request);
    }

    private static async Task AssertRefusedForSupersededBaseAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("Allocate a new draft from the active generation", problem.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    private async Task<(string EdgeTable, string VertexTable)> GetActiveTablesAsync(string datasetId)
    {
        var response = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}");
        using var dataset = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (dataset.RootElement.GetProperty("edgeTable").GetString()!, dataset.RootElement.GetProperty("vertexTable").GetString()!);
    }

    private async Task<List<string>> ReadActiveVerticesAsync(string datasetId)
    {
        var (_, vertexTable) = await GetActiveTablesAsync(datasetId);
        return await ReadStringsAsync(
            $"""SELECT format('%s: %s', vertex_ref, ST_AsText(the_geom)) FROM {vertexTable} ORDER BY vertex_ref COLLATE "C";""");
    }

    private Task<List<string>> ReadStagedEdgeIdsAsync(string datasetId, long generation)
        => ReadStringsAsync(
            $"""
            SELECT edge_id FROM honua.network_topology_edge_edits
            WHERE dataset_id = '{datasetId}' AND generation = {generation}
            ORDER BY edge_id COLLATE "C";
            """);

    private async Task<List<string>> ReadActiveEdgesAsync(string datasetId)
    {
        var (edgeTable, vertexTable) = await GetActiveTablesAsync(datasetId);
        return await ReadStringsAsync(
            $"""
            SELECT format('%s: %s->%s cost %s/%s', e.edge_ref, sv.vertex_ref, tv.vertex_ref, e.cost, e.reverse_cost)
            FROM {edgeTable} e
            JOIN {vertexTable} sv ON sv.id = e.source
            JOIN {vertexTable} tv ON tv.id = e.target
            ORDER BY e.edge_ref COLLATE "C";
            """);
    }

    private Task<List<string>> ReadStagedRestrictionsAsync(string datasetId, long generation)
        => ReadStringsAsync(
            $"""
            SELECT format('%s: %s via %s to %s %s %s', restriction_id, from_edge_id, via_vertex_id, to_edge_id, kind, penalty)
            FROM honua.network_topology_restriction_edits
            WHERE dataset_id = '{datasetId}' AND generation = {generation}
            ORDER BY restriction_id COLLATE "C";
            """);

    private async Task<List<string>> ReadStringsAsync(string sql)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_DraftAllocatedBeforeAnotherPromotion_Returns409AndKeepsTheOtherDraftsEdges()
    {
        var datasetId = await RegisterDatasetAsync("superseded", edgeCount: 2);
        var draftB = await BuildReadyGenerationAsync(datasetId, new { AddEdges = new[] { EdgeDto("from-b", ("1", "3"), cost: "5") } });
        var draftC = await BuildReadyGenerationAsync(datasetId, new { AddEdges = new[] { EdgeDto("from-c", ("3", "1"), cost: "6") } });
        await PromoteActiveToAsync(datasetId, draftC);

        using var response = await RequestPromotionOverActiveAsync(datasetId, draftB);

        await AssertRefusedForSupersededBaseAsync(response);
        Assert.Equal(draftC, (await GetActiveGenerationAsync(datasetId)).ActiveGeneration);
        var activeEdges = await ReadActiveEdgesAsync(datasetId);
        Assert.Contains(activeEdges, edge => edge.StartsWith("from-c:", StringComparison.Ordinal));
        Assert.DoesNotContain(activeEdges, edge => edge.StartsWith("from-b:", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_CandidateWithoutRecordedBase_Returns409()
    {
        var datasetId = await RegisterDatasetAsync("nobase", edgeCount: 1);
        var candidate = await BuildReadyGenerationAsync(datasetId);
        Assert.Single(await ReadStringsAsync(
            $"""
            UPDATE honua.network_topology_generations SET base_generation = NULL
            WHERE dataset_id = '{datasetId}' AND generation = {candidate}
            RETURNING dataset_id;
            """));

        using var response = await RequestPromotionOverActiveAsync(datasetId, candidate);

        await AssertRefusedForSupersededBaseAsync(response);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_CandidateNotReady_Returns409()
    {
        var datasetId = await RegisterDatasetAsync("notready");
        var allocateResponse = await _client.PostAsync($"/api/v1/admin/network-datasets/{datasetId}/generations", content: null);
        using var allocateDoc = JsonDocument.Parse(await allocateResponse.Content.ReadAsStringAsync());
        var candidate = allocateDoc.RootElement.GetProperty("generation").GetInt64();
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = candidate, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
                options: _jsonOptions),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_MissingIdempotencyKey_Returns400()
    {
        var datasetId = await RegisterDatasetAsync("noidem");
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/admin/network-datasets/{datasetId}/promote",
            new { TargetGeneration = activeGeneration, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
            _jsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_ConcurrentCandidates_OnlyOneWins()
    {
        var datasetId = await RegisterDatasetAsync("race");
        var candidateA = await BuildReadyGenerationAsync(datasetId);
        var candidateB = await BuildReadyGenerationAsync(datasetId);
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);

        async Task<HttpResponseMessage> PromoteAsync(long candidate)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
            {
                Content = JsonContent.Create(
                    new { TargetGeneration = candidate, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
                    options: _jsonOptions),
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return await _client.SendAsync(request);
        }

        var results = await Task.WhenAll(PromoteAsync(candidateA), PromoteAsync(candidateB));

        var succeeded = results.Count(r => r.StatusCode == HttpStatusCode.OK);
        var conflicted = results.Count(r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(1, succeeded);
        Assert.Equal(1, conflicted);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/rollback")]
    public async Task Rollback_ToRetiredGeneration_Reactivates()
    {
        var datasetId = await RegisterDatasetAsync("rollback");
        var candidate = await BuildReadyGenerationAsync(datasetId);
        var (originalActive, originalRowVersion) = await GetActiveGenerationAsync(datasetId);

        using var promoteRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = candidate, ExpectedActiveGeneration = originalActive, ExpectedActiveRowVersion = originalRowVersion },
                options: _jsonOptions),
        };
        promoteRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var promoteResponse = await _client.SendAsync(promoteRequest);
        Assert.Equal(HttpStatusCode.OK, promoteResponse.StatusCode);

        var (newActive, newActiveRowVersion) = await GetActiveGenerationAsync(datasetId);
        Assert.Equal(candidate, newActive);

        using var rollbackRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/rollback")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = originalActive, ExpectedActiveGeneration = newActive, ExpectedActiveRowVersion = newActiveRowVersion },
                options: _jsonOptions),
        };
        rollbackRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var rollbackResponse = await _client.SendAsync(rollbackRequest);

        Assert.Equal(HttpStatusCode.OK, rollbackResponse.StatusCode);
        var dto = await rollbackResponse.Content.ReadFromJsonAsync<NetworkTopologyPromotionDto>(_jsonOptions);
        Assert.Equal("rollback", dto!.Kind);
        Assert.Equal(originalActive, dto.ToGeneration);

        var (finalActive, _) = await GetActiveGenerationAsync(datasetId);
        Assert.Equal(originalActive, finalActive);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/rollback")]
    public async Task Rollback_ToNonRetiredGeneration_Returns409()
    {
        var datasetId = await RegisterDatasetAsync("badrollback");
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/rollback")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = activeGeneration, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
                options: _jsonOptions),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/network-datasets/{id}/promote")]
    public async Task Promote_SameIdempotencyKeyReplayed_ReturnsSameResultWithoutDoublePromoting()
    {
        var datasetId = await RegisterDatasetAsync("idemreplay");
        var candidate = await BuildReadyGenerationAsync(datasetId);
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);
        var idempotencyKey = Guid.NewGuid().ToString();

        async Task<HttpResponseMessage> Send()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
            {
                Content = JsonContent.Create(
                    new { TargetGeneration = candidate, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
                    options: _jsonOptions),
                Headers = { { "Idempotency-Key", idempotencyKey } },
            };
            return await _client.SendAsync(request);
        }

        var first = await Send();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstDto = await first.Content.ReadFromJsonAsync<NetworkTopologyPromotionDto>(_jsonOptions);

        var second = await Send();
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondDto = await second.Content.ReadFromJsonAsync<NetworkTopologyPromotionDto>(_jsonOptions);

        Assert.Equal(firstDto!.PromotionId, secondDto!.PromotionId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}/promotions")]
    public async Task ListHistory_AfterPromotion_IncludesEntry()
    {
        var datasetId = await RegisterDatasetAsync("history");
        var candidate = await BuildReadyGenerationAsync(datasetId);
        var (activeGeneration, activeRowVersion) = await GetActiveGenerationAsync(datasetId);

        using var promoteRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/network-datasets/{datasetId}/promote")
        {
            Content = JsonContent.Create(
                new { TargetGeneration = candidate, ExpectedActiveGeneration = activeGeneration, ExpectedActiveRowVersion = activeRowVersion },
                options: _jsonOptions),
        };
        promoteRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        await _client.SendAsync(promoteRequest);

        var response = await _client.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/promotions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var history = await response.Content.ReadFromJsonAsync<NetworkTopologyPromotionDto[]>(_jsonOptions);
        Assert.NotNull(history);
        Assert.Contains(history!, h => h.ToGeneration == candidate);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/network-datasets/{id}/promotions")]
    [SecurityTest]
    public async Task ListHistory_Anonymous_IsDenied()
    {
        var datasetId = await RegisterDatasetAsync("anon");
        using var anonymous = _fixture.CreateClient();

        var response = await anonymous.GetAsync($"/api/v1/admin/network-datasets/{datasetId}/promotions");

        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"expected 401/403 for anonymous admin access but got {(int)response.StatusCode}");
    }

    private sealed class NoOpJobExecutionContext(string operationId) : IJobExecutionContext
    {
        public string OperationId { get; } = operationId;

        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
