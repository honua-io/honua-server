// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Fact]
    public async Task ImportConfigurationAsync_WithCountingHandler_PushesAmbientRecorderAndCountsAllHttpRequests()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        using var countingHandler = new MigrationRequestCountingHandler(NullLogger<MigrationRequestCountingHandler>.Instance)
        {
            InnerHandler = new FixtureHttpHandler(fixture.Responses)
        };
        var service = CreateService(countingHandler, new RecordingLayerPublishingService(), new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        result.Success.Should().BeTrue();
        result.RunMetrics.Should().NotBeNull();
        result.RunMetrics!.Totals.SourceRequestCount.Should().NotBeNull();
        result.RunMetrics.Totals.SourceRequestCount!.Value.Should().BeGreaterThan(1);
        result.RunMetrics.Totals.BytesRead.Should().NotBeNull();
        result.RunMetrics.Totals.BytesRead!.Value.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ScanSourceAsync_WithCountingHandler_PushesAmbientRecorderIntoScope()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var sawRecorderCount = 0;
        using var observer = new AmbientRecorderObservingHandler(
            new FixtureHttpHandler(fixture.Responses),
            () => sawRecorderCount++);
        var service = CreateService(observer);

        var inventory = await service.ScanSourceAsync(new GeoServerDiscoveryRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TimeoutSeconds = 5
        });

        inventory.Resources.Should().NotBeEmpty();
        sawRecorderCount.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task ImportConfigurationAsync_ApplyProgress_StaysMonotonicallyBoundedWithinPlanStepCount()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var progress = new ListProgress<GeoServerImportProgress>();
        var service = CreateService(
            new FixtureHttpHandler(fixture.Responses),
            new RecordingLayerPublishingService(),
            new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture), progress);

        result.Success.Should().BeTrue();
        var totalSteps = result.ApplyPlan!.Summary.TotalStepCount;
        totalSteps.Should().BeGreaterThan(0);

        var stepUpdates = progress.Values
            .Where(static item => item.CurrentPhase is not null &&
                item.CurrentPhase.StartsWith("Processed GeoServer migration step ", StringComparison.Ordinal))
            .ToArray();
        stepUpdates.Should().HaveCount(totalSteps);
        stepUpdates.Select(static item => item.ResourcesProcessed).Should().Equal(Enumerable.Range(1, totalSteps));
        stepUpdates.Select(static item => item.CurrentPhase)
            .Should().Equal(Enumerable.Range(1, totalSteps).Select(n => $"Processed GeoServer migration step {n} of {totalSteps}"));
        stepUpdates.Should().OnlyContain(item => item.PercentComplete <= 100d);

        var processedSequence = progress.Values.Select(static item => item.ResourcesProcessed).ToArray();
        processedSequence.Should().BeInAscendingOrder();
        progress.Values.Last().ResourcesProcessed.Should().Be(totalSteps);
        progress.Values.Last().EstimatedTotalResources.Should().Be(totalSteps);
        progress.Values.Last().PercentComplete.Should().Be(100d);
    }

    [Fact]
    public async Task ImportConfigurationAsync_WithCollidingNormalizedWorkspaceNames_HoldsEntriesForReviewInsteadOfReportingAlreadyApplied()
    {
        var fixture = BuildCollidingWorkspacesFixture(LoadFixture("CatalogApplySlice"));
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var service = CreateService(
            new FixtureHttpHandler(fixture.Responses),
            new RecordingLayerPublishingService(),
            catalogWriter);

        var result = await service.ImportConfigurationAsync(new GeoServerImportRequest
        {
            GeoServerRestUrl = fixture.ServiceUrl,
            TargetHonuaUrl = "https://honua.example.test",
            DryRun = false,
            ApplyMode = true,
            ImportStyles = false,
            AutoPublishLayers = true,
            RequestTimeoutSeconds = 5
        });

        result.Success.Should().BeTrue();
        var workspaceSteps = result.ApplyExecution!.StepResults
            .Where(static step => step.Kind == "workspace")
            .ToArray();
        workspaceSteps.Should().HaveCount(2);
        workspaceSteps.Should().OnlyContain(static step => step.Outcome == "manual-review");
        catalogWriter.Requests.Should().NotContain(static request => request.ServiceName == "roads-a");
    }

    [Fact]
    public async Task ImportConfigurationAsync_WithCaseVariantDataStoreNames_SucceedsWithoutThrowing()
    {
        var fixture = BuildCaseVariantDataStoreFixture(LoadFixture("CatalogApplySlice"));
        var publisher = new RecordingLayerPublishingService();
        var catalogWriter = new RecordingMigrationCatalogWriter();
        var service = CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter);

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        result.Success.Should().BeTrue();
        result.ApplyExecution!.StepResults.Should().ContainSingle(static step =>
            step.SourceId == "layer:ops:roads" && step.Outcome == "applied");
    }

    [Fact]
    public async Task ImportConfigurationAsync_WhenRunCatalogCompletionWriteFails_PreservesResultAndEvidenceWithWarning()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var runCatalog = new FailingCompletionRunCatalog();
        var service = CreateServiceWithRunCatalog(new FixtureHttpHandler(fixture.Responses), runCatalog);

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture) with { JobId = "job-drop-1" });

        result.Success.Should().BeTrue();
        result.ApplyPlan.Should().NotBeNull();
        result.ApplyExecution.Should().NotBeNull();
        result.ReconciliationBundle.Should().NotBeNull();
        result.Warnings.Should().Contain(warning =>
            warning.Contains("run catalog", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ImportConfigurationAsync_ApplyRunMetrics_RecordsResourceCountOnceInsteadOfTripleCounting()
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var service = CreateService(
            new FixtureHttpHandler(fixture.Responses),
            new RecordingLayerPublishingService(),
            new RecordingMigrationCatalogWriter());

        var result = await service.ImportConfigurationAsync(OpsApplyRequest(fixture));

        result.Success.Should().BeTrue();
        result.RunMetrics.Should().NotBeNull();
        result.RunMetrics!.Totals.ResourceCount.Should().Be(result.ApplyPlan!.Summary.TotalStepCount);
    }

    private static GeoServerImportService CreateServiceWithRunCatalog(
        HttpMessageHandler handler,
        IMigrationRunCatalog runCatalog)
    {
        var httpClient = new HttpClient(handler);
        var restClient = new GeoServerRestClient(
            httpClient,
            NullLogger<GeoServerRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        return new GeoServerImportService(
            restClient,
            new StubDatabaseConnectionProvider(),
            new StubCrsRegistry(),
            NullLogger<GeoServerImportService>.Instance,
            layerPublishingService: new RecordingLayerPublishingService(),
            catalogWriter: new RecordingMigrationCatalogWriter())
        {
            MigrationRunCatalog = runCatalog
        };
    }

    private static FixtureScenario BuildCollidingWorkspacesFixture(FixtureScenario baseFixture)
    {
        var responses = new Dictionary<string, string>(baseFixture.Responses, StringComparer.Ordinal)
        {
            ["/geoserver/rest/workspaces.json"] = """{"workspaces":{"workspace":[{"name":"roads-a"},{"name":"roads_a"}]}}""",
            ["/geoserver/rest/workspaces/roads-a.json"] = """{"workspace":{"name":"roads-a"}}""",
            ["/geoserver/rest/workspaces/roads-a/datastores.json"] = """{"dataStores":{"dataStore":""}}""",
            ["/geoserver/rest/workspaces/roads-a/coveragestores.json"] = """{"coverageStores":{"coverageStore":""}}""",
            ["/geoserver/rest/workspaces/roads-a/layers.json"] = """{"layers":{"layer":""}}""",
            ["/geoserver/rest/workspaces/roads-a/layergroups.json"] = """{"layerGroups":{"layerGroup":""}}""",
            ["/geoserver/rest/workspaces/roads-a/styles.json"] = """{"styles":{"style":""}}""",
            ["/geoserver/rest/workspaces/roads_a.json"] = """{"workspace":{"name":"roads_a"}}""",
            ["/geoserver/rest/workspaces/roads_a/datastores.json"] = """{"dataStores":{"dataStore":""}}""",
            ["/geoserver/rest/workspaces/roads_a/coveragestores.json"] = """{"coverageStores":{"coverageStore":""}}""",
            ["/geoserver/rest/workspaces/roads_a/layers.json"] = """{"layers":{"layer":""}}""",
            ["/geoserver/rest/workspaces/roads_a/layergroups.json"] = """{"layerGroups":{"layerGroup":""}}""",
            ["/geoserver/rest/workspaces/roads_a/styles.json"] = """{"styles":{"style":""}}"""
        };
        return baseFixture with { Responses = responses };
    }

    private static FixtureScenario BuildCaseVariantDataStoreFixture(FixtureScenario baseFixture)
    {
        var responses = new Dictionary<string, string>(baseFixture.Responses, StringComparer.Ordinal)
        {
            ["/geoserver/rest/workspaces/ops/datastores.json"] = """{"dataStores":{"dataStore":[{"name":"PG"},{"name":"pg"}]}}"""
        };
        var upperStore = JsonNode.Parse(responses["/geoserver/rest/workspaces/ops/datastores/pg.json"])!;
        upperStore["dataStore"]!["name"] = "PG";
        responses["/geoserver/rest/workspaces/ops/datastores/PG.json"] = upperStore.ToJsonString();
        return baseFixture with { Responses = responses };
    }

    private sealed class AmbientRecorderObservingHandler(HttpMessageHandler innerHandler, Action onAmbientSeen)
        : DelegatingHandler(innerHandler)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (MigrationMetricsAmbient.Current is not null)
            {
                onAmbientSeen();
            }

            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class StubDatabaseConnectionProvider : IDatabaseConnectionProvider
    {
        public string GetConnectionString() => "Host=localhost;Database=honua";

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }

    private sealed class StubCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(srid switch
            {
                3857 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth, false),
                4326 => new CrsDefinition("http://www.opengis.net/def/crs/EPSG/0/4326", 4326, AxisOrder.EastNorth, true),
                _ => null
            });

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(srid is 3857 or 4326);
    }

    private sealed class FailingCompletionRunCatalog : IMigrationRunCatalog
    {
        public Task<MigrationRunRecord> RecordStartedAsync(MigrationRunRecord record, CancellationToken cancellationToken = default)
            => Task.FromResult(record);

        public Task<MigrationRunRecord?> RecordCompletedAsync(
            string runId,
            MigrationRunStatus status,
            DateTimeOffset completedAt,
            string? evidencePackRef,
            string? evidencePackFingerprint,
            string? evidencePackBody,
            string? statusNote,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated database connection drop while recording completion.");

        public Task<MigrationRunRecord?> CancelAsync(string runId, DateTimeOffset cancelledAt, string? statusNote, CancellationToken cancellationToken = default)
            => Task.FromResult<MigrationRunRecord?>(null);

        public Task<MigrationRunRecord?> GetAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult<MigrationRunRecord?>(null);

        public Task<MigrationRunListPage> ListAsync(MigrationRunListQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new MigrationRunListPage { Items = [], TotalCount = 0, Limit = query.Limit, Offset = query.Offset });

        public Task<string?> GetEvidencePackAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<MigrationRunRecord?> RecordScorecardAsync(string runId, string scorecardFingerprint, string scorecardBody, CancellationToken cancellationToken = default)
            => Task.FromResult<MigrationRunRecord?>(null);

        public Task<string?> GetScorecardAsync(string runId, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }
}
