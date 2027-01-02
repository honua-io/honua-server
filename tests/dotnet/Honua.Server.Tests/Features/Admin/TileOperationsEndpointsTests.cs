// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Server.Features.Admin.TileOperations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Admin;

// Tile operations run as execution jobs, so these hosts compose the job store, queue and worker.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Tile)]
public sealed class TileOperationsEndpointsTests(TileOperationsEndpointsTests.TileHost host) : IClassFixture<TileOperationsEndpointsTests.TileHost>
{
    private readonly WebAppFixture _fixture = host.Fixture;
    private readonly HttpClient _client = host.Client;

    // One host per class: every case starts its own jobs and reads them back by id, and the job
    // lists are only checked for the case's own jobs, so cases share the host and its job substrate.
    public sealed class TileHost : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = new WebAppFixture().WithProductionJobSubstrate();

        internal HttpClient Client { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            await Fixture.InitializeAsync();
            await Fixture.Postgres.DataSource.ClearJobSubstrateAsync();
            Client = Fixture.Client;
        }

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task StartJob_WhenInvalidateRequest_ReturnsAccepted()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", new
        {
            operation = "invalidate",
            layerId = WebAppFixture.TestLayerId
        });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        GetPropertyCaseInsensitive(json.RootElement, "jobId").GetString().Should().NotBeNullOrWhiteSpace();
        response.Headers.Location!.OriginalString.Should().Be(GetPropertyCaseInsensitive(json.RootElement, "statusUrl").GetString());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs/{jobId}")]
    public async Task GetJobStatus_WhenExists_ReturnsProgress()
    {
        var jobId = await StartInvalidateJobAsync();
        var response = await _client.GetAsync($"/api/v1/admin/tile-operations/jobs/{jobId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        GetPropertyCaseInsensitive(json.RootElement, "jobId").GetString().Should().Be(jobId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs")]
    public async Task ListJobs_ReturnsCollection()
    {
        var response = await _client.GetAsync("/api/v1/admin/tile-operations/jobs?activeOnly=false");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobs = GetPropertyCaseInsensitive(json.RootElement, "jobs");
        jobs.ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs/{jobId}/cancel")]
    public async Task CancelJob_WhenCalled_ReturnsKnownStatus()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs/nonexistent/cancel", new { });
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs/{jobId}/retry")]
    public async Task RetryJob_WhenFailed_ReturnsAccepted()
    {
        var failedJobId = await StartUnsupportedSeedJobAndWaitForFailureAsync();

        var retryResponse = await _client.PostAsJsonAsync($"/api/v1/admin/tile-operations/jobs/{failedJobId}/retry", new { });
        retryResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);

        using var json = JsonDocument.Parse(await retryResponse.Content.ReadAsStringAsync());
        var retryJobId = GetPropertyCaseInsensitive(json.RootElement, "retryJobId").GetString();
        retryJobId.Should().NotBeNullOrWhiteSpace();
        retryJobId.Should().NotBe(failedJobId);
        retryResponse.Headers.Location!.OriginalString.Should().Be($"/api/v1/admin/tile-operations/jobs/{retryJobId}");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task StartJob_WithInvalidOperation_Returns400()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", new
        {
            operation = "not-a-real-operation",
            layerId = WebAppFixture.TestLayerId
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // The job would clamp each of these and run different work than asked, so the request is refused up front.
    public static TheoryData<string, string> OutOfRangeSeedRequests => new()
    {
        { """{"operation":"seed","minZoom":-1,"maxZoom":2}""", "'minZoom' must be between" },
        { """{"operation":"seed","minZoom":0,"maxZoom":40}""", "'maxZoom' must be between" },
        { """{"operation":"seed","maxTiles":0}""", "'maxTiles' must be at least 1" },
        { """{"operation":"seed","bbox":[-200,-10,10,10]}""", "longitude -180..180" },
        { """{"operation":"seed","bbox":[-10,-95,10,10]}""", "latitude -90..90" },
        { """{"operation":"seed","bbox":[-10,20,10,10]}""", "minLat less than or equal to maxLat" },
        { """{"operation":"seed","bbox":[170,-10,-170,10]}""", "crosses the antimeridian" },
    };

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    [MemberData(nameof(OutOfRangeSeedRequests))]
    public async Task StartJob_WithOutOfRangeExtent_Returns400NamingTheRule(string body, string expectedDetail)
    {
        var response = await PostTileOperationAsync(body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        GetPropertyCaseInsensitive(problem.RootElement, "detail").GetString().Should().Contain(expectedDetail);
    }

    // The limits themselves and the whole world (latitude is clipped to Web Mercator while the job runs) stay accepted.
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task StartJob_AtTheExtentLimits_IsAccepted()
    {
        var response = await PostTileOperationAsync(
            """{"operation":"invalidate","minZoom":0,"maxZoom":18,"maxTiles":1,"bbox":[-180,-90,180,90]}""");

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs/{jobId}")]
    public async Task GetJobStatus_NonexistentId_Returns404()
    {
        var response = await _client.GetAsync($"/api/v1/admin/tile-operations/jobs/{Guid.NewGuid():N}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs/{jobId}/cancel")]
    public async Task CancelJob_ActiveJob_ReturnsOk()
    {
        // Seed a Queued TileCache record without enqueueing it so the worker cannot race ahead of cancel.
        var jobId = await SeedTileJobAsync(ExecutionJobStatus.Queued);
        var response = await _client.PostAsJsonAsync($"/api/v1/admin/tile-operations/jobs/{jobId}/cancel", new { });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        GetPropertyCaseInsensitive(json.RootElement, "jobId").GetString().Should().Be(jobId);
        GetPropertyCaseInsensitive(json.RootElement, "message").GetString().Should().Be("Cancellation requested.");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs/{jobId}/cancel")]
    public async Task CancelJob_TerminalJob_ReturnsBadRequest()
    {
        var jobId = await SeedTileJobAsync(ExecutionJobStatus.Succeeded);
        var response = await _client.PostAsJsonAsync($"/api/v1/admin/tile-operations/jobs/{jobId}/cancel", new { });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        GetPropertyCaseInsensitive(json.RootElement, "detail").GetString().Should().Contain("cannot be cancelled");
    }

    private async Task<string> SeedTileJobAsync(ExecutionJobStatus status)
    {
        var jobId = $"tile-cancel-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var spec = TileCacheExecutionSpecBuilder.Build(
            new TileOperationStartRequest
            {
                Operation = "invalidate",
                LayerId = WebAppFixture.TestLayerId
            },
            schemaName: null,
            new TileCacheBatchOptions());
        var jobStore = _fixture.GetService<IExecutionJobStore>();
        await jobStore.TryCreateAsync(new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status.IsTerminal() ? now : null,
            CurrentPhase = status.ToString(),
            Spec = spec
        });
        return jobId;
    }

    private async Task<HttpResponseMessage> PostTileOperationAsync(string body)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        request["layerId"] = WebAppFixture.TestLayerId;
        return await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", request);
    }

    private async Task<string> StartInvalidateJobAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", new
        {
            operation = "invalidate",
            layerId = WebAppFixture.TestLayerId
        });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return GetPropertyCaseInsensitive(json.RootElement, "jobId").GetString()!;
    }

    private async Task<string> StartUnsupportedSeedJobAndWaitForFailureAsync()
    {
        var startResponse = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", new
        {
            operation = "seed",
            layerId = WebAppFixture.TestLayerId,
            tileMatrixSetId = "UnsupportedSet"
        });

        startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var startJson = JsonDocument.Parse(await startResponse.Content.ReadAsStringAsync());
        var jobId = GetPropertyCaseInsensitive(startJson.RootElement, "jobId").GetString()!;

        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < timeout)
        {
            var statusResponse = await _client.GetAsync($"/api/v1/admin/tile-operations/jobs/{jobId}");
            statusResponse.StatusCode.Should().Be(HttpStatusCode.OK);

            using var statusJson = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync());
            var status = (OperationStatus)GetPropertyCaseInsensitive(statusJson.RootElement, "status").GetInt32();
            if (status == OperationStatus.Failed)
            {
                return jobId;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Timed out waiting for tile seed job to fail.");
    }

    private static JsonElement GetPropertyCaseInsensitive(JsonElement element, string propertyName)
    {
        foreach (var property in element.EnumerateObject()
            .Where(property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)))
        {
            return property.Value;
        }

        throw new KeyNotFoundException($"Property '{propertyName}' was not found.");
    }
}

