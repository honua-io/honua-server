// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using Honua.Core.Features.Infrastructure.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.TestKit.Extensions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Import;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public partial class GeoServerImportEndpointTests : IAsyncLifetime
{
    private readonly DatabaseFixtureAdapter _database;
    private readonly TestGeoServerImportService _importService = new(TimeSpan.FromMilliseconds(250));
    private WebAppFixture? _fixture;
    private HttpClient? _client;

    public GeoServerImportEndpointTests(DatabaseFixtureAdapter database)
    {
        _database = database;
    }

    public Task InitializeAsync() => _database.DataSource.ClearJobSubstrateAsync();

    public async Task DisposeAsync()
    {
        if (_fixture is not null)
        {
            await _fixture.DisposeAsync();
        }
        await _database.DataSource.ClearJobSubstrateAsync();
    }

    // Tests that build their own isolated job-substrate host must not share the database
    // with a second live default worker, so the default host starts only when used.
    private async Task<HttpClient> GetDefaultClientAsync()
    {
        if (_client is not null)
        {
            return _client;
        }

        // The geoserver import endpoints are gated behind the Enterprise "import.geoserver"
        // entitlement (FeatureCatalog); without an Enterprise license every discover/start
        // request short-circuits to 402 before reaching the behavior under test.
        _fixture = new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IGeoServerImportService>(_importService);
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
        return _client;
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/discover")]
    public async Task Discover_WithMissingGeoServerUrl_ReturnsBadRequest()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/discover", new { });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("GeoServerRestUrl is required");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/discover")]
    public async Task Discover_WithInvalidUrl_ReturnsBadRequest()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/discover", new
        {
            GeoServerRestUrl = "not-a-valid-url"
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(GeoServerServiceUrlValidation.InvalidHttpsUrlMessage);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/discover")]
    public async Task Discover_WithValidUrl_ReturnsServiceInfo()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/discover", new
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var content = await response.Content.ReadFromJsonAsync<JsonDocument>();
        content.Should().NotBeNull();
        content!.RootElement.GetProperty("geoServerRestUrl").GetString().Should().Be("https://example.com/geoserver/rest");
        content.RootElement.GetProperty("version").GetString().Should().Be("2.28.0");
        content.RootElement.GetProperty("workspaces").GetArrayLength().Should().Be(1);
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/geoserver/discover")]
    [InlineData("discover", "TimeoutSeconds", 0)]
    [InlineData("discover", "TimeoutSeconds", int.MaxValue)]
    [InlineData("start", "RequestTimeoutSeconds", 0)]
    [InlineData("start", "RequestTimeoutSeconds", int.MaxValue)]
    public async Task ImportRequest_WithTimeoutOutOfRange_ReturnsBadRequest(string operation, string field, int seconds)
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync($"/api/v1/admin/import/geoserver/{operation}", new Dictionary<string, object>
        {
            ["geoServerRestUrl"] = "https://example.com/geoserver/rest",
            ["dryRun"] = true,
            [JsonNamingPolicy.CamelCase.ConvertName(field)] = seconds
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain($"{field} must be");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    public async Task Start_WithMissingGeoServerUrl_ReturnsBadRequest()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
        {
            DryRun = true
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("GeoServerRestUrl is required");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    public async Task Start_WithoutDryRunAndWithoutApplyMode_ReturnsSafetyGateError()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            DryRun = false
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync())
            .Should().Contain("applyMode=true");
        _importService.ImportRequests.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    public async Task Start_WithoutDryRun_QueuesApplyPlanJob()
    {
        var client = await GetDefaultClientAsync();
        var startResponse = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            DryRun = false,
            ApplyMode = true
        });

        startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var jobId = await GetJobIdAsync(startResponse);

        using var completed = await WaitForJobStatusAsync(jobId, "Completed", TimeSpan.FromSeconds(20));
        completed.RootElement.GetProperty("progress").GetProperty("currentPhase").GetString().Should().Be("Apply plan generated");
        completed.RootElement.GetProperty("progress").GetProperty("applyPlan").GetProperty("replayToken").GetString()
            .Should().MatchRegex("^sha256:[0-9a-f]{64}$");
        _importService.ImportRequests.Should().ContainSingle()
            .Which.DryRun.Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    public async Task Start_WithPlaintextPassword_ReturnsBadRequest()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            Username = "admin",
            Password = "plaintext-secret",
            DryRun = true
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("passwordSecretReference");
    }

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    [InlineData("overwriteExisting")]
    [InlineData("maxRetries")]
    [InlineData("batchSize")]
    [InlineData("unsupportedDataStoreBehavior")]
    [InlineData("unsupportedLayerBehavior")]
    [InlineData("continueOnResourceFailure")]
    [InlineData("workspaceNameMappings")]
    [InlineData("defaultWorkspaceName")]
    public async Task Start_WithUnsupportedOption_ReturnsBadRequestExplainingActualBehavior(string option)
    {
        var client = await GetDefaultClientAsync();
        object body = option switch
        {
            "overwriteExisting" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, OverwriteExisting = true },
            "maxRetries" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, MaxRetries = 5 },
            "batchSize" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, BatchSize = 25 },
            "unsupportedDataStoreBehavior" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, ImportOptions = new { UnsupportedDataStoreBehavior = UnsupportedResourceBehavior.FailImport } },
            "unsupportedLayerBehavior" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, ImportOptions = new { UnsupportedLayerBehavior = UnsupportedResourceBehavior.Skip } },
            "continueOnResourceFailure" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, ImportOptions = new { ContinueOnResourceFailure = false } },
            "workspaceNameMappings" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, ImportOptions = new { WorkspaceNameMappings = new Dictionary<string, string> { ["src"] = "dst" } } },
            "defaultWorkspaceName" => new { GeoServerRestUrl = "https://example.com/geoserver/rest", DryRun = true, ImportOptions = new { DefaultWorkspaceName = "custom-ws" } },
            _ => throw new ArgumentOutOfRangeException(nameof(option))
        };

        var response = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(option);
        _importService.ImportRequests.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    public async Task Start_WithSecretReferencePassword_DoesNotPersistPlaintextSecrets_AndWorkerReceivesResolvedValue()
    {
        const string envKey = "HONUA_TEST_GEOSERVER_IMPORT_PASSWORD";
        const string envValue = "resolved-geoserver-secret";
        var previousValue = Environment.GetEnvironmentVariable(envKey);
        var isolatedImportService = new TestGeoServerImportService(TimeSpan.FromMilliseconds(25));
        var isolatedFixture = new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IGeoServerImportService>(isolatedImportService);

        Environment.SetEnvironmentVariable(envKey, envValue);

        try
        {
            await isolatedFixture.InitializeAsync();

            var startResponse = await isolatedFixture.Client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
            {
                GeoServerRestUrl = "https://example.com/geoserver/rest",
                Username = "admin",
                PasswordSecretReference = $"env:{envKey}",
                DryRun = false,
                ApplyMode = true
            });

            startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var jobId = await GetJobIdAsync(startResponse);

            var requestPayload = (await isolatedFixture.Services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId))!.Spec.Parameters["honua.import.request"];
            requestPayload.Should().Contain($"\"passwordSecretReference\":\"env:{envKey}\"");
            requestPayload.Should().NotContain(envValue);
            requestPayload.Should().NotContain("\"password\":");

            using var completed = await WaitForJobStatusAsync(isolatedFixture.Client, jobId, "Completed", TimeSpan.FromSeconds(20));
            completed.RootElement.GetProperty("jobId").GetString().Should().Be(jobId);
            completed.RootElement.GetProperty("status").GetString().Should().Be("Completed");
            var completedPayload = completed.RootElement.GetRawText();
            completedPayload.Should().Contain("\"applyPlan\"");
            completedPayload.Should().NotContain(envValue);
            completedPayload.Should().NotContain("passwordSecretReference");

            isolatedImportService.ImportRequests.Should().ContainSingle();
            isolatedImportService.ImportRequests.Single().Password.Should().Be(envValue);
            isolatedImportService.ImportRequests.Single().PasswordSecretReference.Should().Be($"env:{envKey}");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, previousValue);
            await isolatedFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/start")]
    public async Task Start_WithValidDryRun_QueuesAndCompletesJob()
    {
        var client = await GetDefaultClientAsync();
        var startResponse = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            DryRun = true
        });

        startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var jobId = await GetJobIdAsync(startResponse);

        var listResponse = await client.GetAsync("/api/v1/admin/import/geoserver/jobs");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await listResponse.Content.ReadAsStringAsync()).Should().Contain(jobId);

        using var completed = await WaitForJobStatusAsync(jobId, "Completed", TimeSpan.FromSeconds(20));
        completed.RootElement.GetProperty("jobId").GetString().Should().Be(jobId);
        completed.RootElement.GetProperty("status").GetString().Should().Be("Completed");
        completed.RootElement.GetProperty("progress").GetProperty("currentPhase").GetString().Should().Be("Dry run completed");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoserver/jobs")]
    public async Task ListJobs_WithQueuedJob_ReturnsActiveJobs()
    {
        var client = await GetDefaultClientAsync();
        var startResponse = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
        {
            GeoServerRestUrl = "https://example.com/geoserver/rest",
            DryRun = true
        });

        startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var jobId = await GetJobIdAsync(startResponse);

        var response = await client.GetAsync("/api/v1/admin/import/geoserver/jobs");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        payload.Should().NotBeNull();
        payload!.RootElement.GetProperty("jobs").EnumerateArray()
            .Select(element => element.GetProperty("jobId").GetString())
            .Should().Contain(jobId);

        using var completed = await WaitForJobStatusAsync(jobId, "Completed", TimeSpan.FromSeconds(20));
        completed.RootElement.GetProperty("status").GetString().Should().Be("Completed");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoserver/jobs/{jobId}")]
    public async Task GetJobStatus_WithNonExistentJob_ReturnsNotFound()
    {
        var client = await GetDefaultClientAsync();
        var response = await client.GetAsync("/api/v1/admin/import/geoserver/jobs/nonexistent123");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("GeoServer import job not found");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/jobs/{jobId}/cancel")]
    public async Task CancelJob_WithQueuedJob_ReturnsCancelled()
    {
        var importService = new TestGeoServerImportService(TimeSpan.Zero);
        var fixture = WithoutGeoServerWorker(new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IGeoServerImportService>(importService));

        try
        {
            await fixture.InitializeAsync();
            var client = fixture.Client;

            var startResponse = await client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
            {
                GeoServerRestUrl = "https://example.com/geoserver/rest",
                DryRun = true
            });

            startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var jobId = await GetJobIdAsync(startResponse);

            var manager = fixture.Services.GetRequiredService<GeoServerImportJobManager>();
            (await manager.ProgressStore.GetProgressAsync(jobId))!.Status.Should().Be(GeoServerImportStatus.Queued);
            var cancelResponse = await client.PostAsync($"/api/v1/admin/import/geoserver/jobs/{jobId}/cancel", null);
            cancelResponse.StatusCode.Should().Be(HttpStatusCode.OK);

            // Delivery after cancellation must neither invoke import nor replace its status.
            await ProcessCancelledDequeuedJobAsync(fixture, jobId).WaitAsync(TimeSpan.FromSeconds(20));
            using var response = await client.GetAsync($"/api/v1/admin/import/geoserver/jobs/{jobId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var cancelled = await response.Content.ReadFromJsonAsync<JsonDocument>();
            cancelled!.RootElement.GetProperty("status").GetString().Should().Be("Cancelled");
            importService.ImportRequests.Should().BeEmpty();
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Endpoint("POST /api/v1/admin/import/geoserver/jobs/{jobId}/cancel")]
    [Endpoint("POST /api/v1/admin/operations/{operationId}/cancel")]
    public async Task CancelJob_AfterDequeueBeforeRequestRead_PreservesCancelledWithoutImporting(bool universalCancel)
    {
        var underlying = new UniversalProgressStore();
        var store = Substitute.For<IUniversalProgressStore>();
        var snapshotRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 0;
        store.GetProgressAsync<GeoServerImportProgress>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var snapshot = await underlying.GetProgressAsync<GeoServerImportProgress>(call.Arg<string>(), call.Arg<CancellationToken>());
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    snapshotRead.SetResult();
                    await releaseRead.Task;
                }
                return snapshot;
            });
        store.GetProgressAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => underlying.GetProgressAsync(call.Arg<string>(), call.Arg<CancellationToken>()));
        store.SetProgressAsync(Arg.Any<string>(), Arg.Any<IOperationProgress>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => underlying.SetProgressAsync(call.Arg<string>(), call.Arg<IOperationProgress>(), call.Arg<TimeSpan?>(), call.Arg<CancellationToken>()));
        store.TrySetProgressAsync(Arg.Any<OperationProgressWrite>(), Arg.Any<OperationStatus>(), Arg.Any<CancellationToken>())
            .Returns(call => underlying.TrySetProgressAsync(call.Arg<OperationProgressWrite>(), call.Arg<OperationStatus>(), call.Arg<CancellationToken>()));
        store.TryReplaceProgressAsync(Arg.Any<OperationProgressWrite>(), Arg.Any<IOperationProgress?>(), Arg.Any<CancellationToken>())
            .Returns(call => underlying.TryReplaceProgressAsync(call.Arg<OperationProgressWrite>(), call.Arg<IOperationProgress?>(), call.Arg<CancellationToken>()));
        var importService = new TestGeoServerImportService(TimeSpan.Zero);
        var fixture = WithoutGeoServerWorker(new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IUniversalProgressStore>(store)
            .ReplaceService<IGeoServerImportService>(importService));
        Task? processing = null;
        try
        {
            await fixture.InitializeAsync();
            var start = await fixture.Client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
            {
                GeoServerRestUrl = "https://example.com/geoserver/rest",
                DryRun = true
            });
            start.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var jobId = await GetJobIdAsync(start);
            var manager = fixture.Services.GetRequiredService<GeoServerImportJobManager>();
            Interlocked.Exchange(ref armed, 1);
            // Drive exactly the dequeue -> first-read boundary without scheduler delays.
            processing = ProcessCancelledDequeuedJobAsync(fixture, jobId);
            await snapshotRead.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var cancelPath = universalCancel
                ? $"/api/v1/admin/operations/{jobId}/cancel"
                : $"/api/v1/admin/import/geoserver/jobs/{jobId}/cancel";
            var cancel = await fixture.Client.PostAsync(cancelPath, null);
            cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
            releaseRead.SetResult();
            await processing.WaitAsync(TimeSpan.FromSeconds(20));
            using var response = await fixture.Client.GetAsync($"/api/v1/admin/import/geoserver/jobs/{jobId}");
            using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
            payload!.RootElement.GetProperty("status").GetString().Should().Be("Cancelled");
            importService.ImportRequests.Should().BeEmpty();
            (await fixture.Services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId))!.Status.Should().Be(Honua.Core.Features.ControlPlane.Domain.ExecutionJobStatus.Cancelled);
        }
        finally
        {
            releaseRead.TrySetResult();
            if (processing != null)
            {
                await processing.WaitAsync(TimeSpan.FromSeconds(20));
            }
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoserver/jobs/{jobId}/cancel")]
    public async Task CancelJob_RejectsStaleWorkerProgressAndTerminalWrites()
    {
        var store = new UniversalProgressStore();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Development");
        var manager = new GeoServerImportJobManager(store, NullLogger<GeoServerImportJobManager>.Instance);
        const string jobId = "cancelled-stale-worker";
        var queued = GeoServerImportProgress.CreateInitial(jobId,
            "https://example.com/geoserver/rest", "https://honua.example.com");
        await manager.ProgressStore.SetProgressAsync(jobId, queued);
        await manager.ProgressStore.SetProgressAsync(jobId, queued with
        {
            Status = GeoServerImportStatus.Cancelled,
            CompletedAt = DateTimeOffset.UtcNow
        });

        foreach (var status in new[]
        {
            GeoServerImportStatus.Queued, GeoServerImportStatus.Discovering,
            GeoServerImportStatus.Completed, GeoServerImportStatus.Failed
        })
        {
            await manager.ProgressStore.SetProgressAsync(jobId, queued with { Status = status });
            (await manager.ProgressStore.GetProgressAsync(jobId))!.Status.Should()
                .Be(GeoServerImportStatus.Cancelled, "a stale worker write must not replace cancellation");
        }
    }

    private static WebAppFixture WithoutGeoServerWorker(WebAppFixture fixture)
        => fixture.ConfigureServices(services =>
        {
            var worker = services.Single(d => d.ServiceType == typeof(IHostedService) &&
                d.ImplementationType == typeof(Honua.ControlPlane.JobExecutionService));
            services.Remove(worker);
        });

    // A cancelled import may report itself by throwing, which the job service records as cancelled;
    // callers assert the durable outcome instead.
    private static async Task ProcessCancelledDequeuedJobAsync(WebAppFixture fixture, string jobId)
    {
        var worker = ActivatorUtilities.CreateInstance<GeoServerImportJobExecutor>(fixture.Services);
        var job = await fixture.Services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId);
        try
        {
            await worker.ExecuteAsync(job!, Substitute.For<IJobExecutionContext>(), CancellationToken.None);
        }
        catch (OperationCanceledException cancelled)
        {
            cancelled.Message.Should().Be("The import was cancelled before it started.");
        }
    }

    private async Task<string> GetJobIdAsync(HttpResponseMessage response)
    {
        using var document = await response.Content.ReadFromJsonAsync<JsonDocument>();
        return document!.RootElement.GetProperty("jobId").GetString()!;
    }

    private Task<JsonDocument> WaitForJobStatusAsync(string jobId, string expectedStatus, TimeSpan timeout)
        => WaitForJobStatusAsync(_client!, jobId, expectedStatus, timeout);

    private static async Task<JsonDocument> WaitForJobStatusAsync(HttpClient client, string jobId, string expectedStatus, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);

        while (DateTimeOffset.UtcNow < deadline)
        {
            var response = await client.GetAsync($"/api/v1/admin/import/geoserver/jobs/{jobId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
            var status = payload!.RootElement.GetProperty("status").GetString();
            if (status == expectedStatus)
            {
                return payload;
            }

            payload.Dispose();
            await Task.Delay(250);
        }

        throw new TimeoutException($"Timed out waiting for GeoServer import job '{jobId}' to reach status '{expectedStatus}'.");
    }

    private sealed class TestGeoServerImportService(TimeSpan delay) : IGeoServerImportService
    {
        public ConcurrentQueue<GeoServerImportRequest> ImportRequests { get; } = new();

        public Task<GeoServerServiceInfo> DiscoverServiceAsync(
            GeoServerDiscoveryRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new GeoServerServiceInfo
            {
                GeoServerRestUrl = request.GeoServerRestUrl,
                Version = "2.28.0",
                Workspaces =
                [
                    new GeoServerWorkspaceInfo
                    {
                        Name = "demo"
                    }
                ],
                DataStores =
                [
                    new GeoServerDataStoreInfo
                    {
                        Name = "states",
                        WorkspaceName = "demo",
                        Type = "PostGIS"
                    }
                ],
                Layers =
                [
                    new GeoServerLayerInfo
                    {
                        Name = "states",
                        WorkspaceName = "demo"
                    }
                ]
            });
        }

        public Task<MigrationSourceInventoryArtifact> ScanSourceAsync(
            GeoServerDiscoveryRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new MigrationSourceInventoryArtifact
            {
                SourceKind = "geoserver-rest",
                Source = new MigrationSourceIdentity
                {
                    DisplayName = "Demo GeoServer",
                    BaseUrl = request.GeoServerRestUrl,
                    Product = "GeoServer",
                    Version = "2.28.0",
                    ServiceType = "REST"
                },
                AuthPosture = new MigrationInventoryAuthPosture
                {
                    Mode = "anonymous",
                    AccessConfirmed = true
                },
                ScanCompleteness = new MigrationInventoryCompleteness
                {
                    Status = "complete"
                },
                Summary = new MigrationInventorySummary
                {
                    ContainerCount = 1,
                    ResourceCount = 1,
                    StyleCount = 0,
                    ExternalDependencyCount = 1,
                    CompatibleCount = 2,
                    PartiallyCompatibleCount = 0,
                    IncompatibleCount = 0
                },
                OverallCompatibility = new MigrationCompatibilityAssessment
                {
                    Level = "compatible",
                    Reason = "Test scan artifact."
                },
                Containers =
                [
                    new MigrationInventoryContainer
                    {
                        Id = "workspace:demo",
                        Kind = "workspace",
                        Name = "demo",
                        Compatibility = new MigrationCompatibilityAssessment
                        {
                            Level = "compatible",
                            Reason = "Workspace can be migrated."
                        }
                    }
                ],
                Resources =
                [
                    new MigrationInventoryResource
                    {
                        Id = "layer:demo:states",
                        ContainerId = "workspace:demo",
                        Kind = "layer",
                        Name = "states",
                        Compatibility = new MigrationCompatibilityAssessment
                        {
                            Level = "compatible",
                            Reason = "Layer can be migrated."
                        }
                    }
                ],
                ExternalDependencies =
                [
                    new MigrationExternalDependency
                    {
                        Id = "datastore:demo:states",
                        ContainerId = "workspace:demo",
                        Kind = "datastore",
                        Name = "states",
                        DependencyType = "PostGIS",
                        Compatibility = new MigrationCompatibilityAssessment
                        {
                            Level = "compatible",
                            Reason = "Dependency can be migrated."
                        }
                    }
                ]
            });
        }

        public Task<GeoServerImportResult> ImportConfigurationAsync(
            GeoServerImportRequest request,
            CancellationToken cancellationToken = default)
            => ImportConfigurationAsync(request, progress: null, cancellationToken);

        public async Task<GeoServerImportResult> ImportConfigurationAsync(
            GeoServerImportRequest request,
            IProgress<GeoServerImportProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            ImportRequests.Enqueue(request);
            var applyPlan = request.DryRun
                ? null
                : MigrationApplyPlanBuilder.Build(MigrationManifestTranslator.Translate(
                    await ScanSourceAsync(new GeoServerDiscoveryRequest
                    {
                        GeoServerRestUrl = request.GeoServerRestUrl
                    }, cancellationToken)));
            var resourceCount = applyPlan?.Summary.TotalStepCount ?? 3;

            var current = GeoServerImportProgress.CreateInitial(
                request.JobId ?? Guid.NewGuid().ToString("N"),
                request.GeoServerRestUrl,
                request.TargetHonuaUrl,
                estimatedTotalResources: resourceCount,
                sourceGeoServerVersion: "2.28.0");
            progress?.Report(current);

            current = current with
            {
                Status = GeoServerImportStatus.Discovering,
                CurrentPhase = "Discovering GeoServer configuration",
                SourceGeoServerVersion = "2.28.0"
            };
            progress?.Report(current);

            await Task.Delay(delay, cancellationToken);

            current = current with
            {
                Status = GeoServerImportStatus.Completed,
                ResourcesProcessed = resourceCount,
                CompletedAt = DateTimeOffset.UtcNow,
                CurrentPhase = request.DryRun ? "Dry run completed" : "Apply plan generated",
                ApplyPlan = applyPlan
            };
            progress?.Report(current);

            return GeoServerImportResult.CreateSuccess(
                    request.GeoServerRestUrl,
                    request.TargetHonuaUrl,
                    workspacesImported: request.DryRun ? 1 : 0,
                    dataStoresImported: request.DryRun ? 1 : 0,
                    layersImported: request.DryRun ? 1 : 0,
                    sourceGeoServerVersion: "2.28.0",
                    wasDryRun: request.DryRun)
                with
            {
                FailedResources = 0,
                ResourcesPlanned = applyPlan?.Summary.TotalStepCount ?? 0,
                ApplyPlan = applyPlan
            };
        }
    }

    private sealed class TrackingDistributedCache : IDistributedCache
    {
        private readonly Dictionary<string, byte[]> _entries = new(StringComparer.Ordinal);
        private readonly object _gate = new();

        public IReadOnlyCollection<string> Keys
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Keys.ToArray();
                }
            }
        }

        public byte[]? Get(string key)
        {
            lock (_gate)
            {
                return _entries.TryGetValue(key, out var value) ? value.ToArray() : null;
            }
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
            => Task.FromResult(Get(key));

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default)
            => Task.CompletedTask;

        public void Remove(string key)
        {
            lock (_gate)
            {
                _entries.Remove(key);
            }
        }

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
        {
            lock (_gate)
            {
                _entries[key] = value.ToArray();
            }
        }

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(GeoServerImportEndpointTests);
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
