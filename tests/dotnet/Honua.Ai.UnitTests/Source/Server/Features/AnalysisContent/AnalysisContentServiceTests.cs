// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Exceptions;
using Honua.Core.Features.AnalysisContent;
using Honua.Core.Features.AnalysisContent.Abstractions;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.NlQuery.Domain;
using Honua.Core.Features.Query;
using Honua.Ai.AnalysisContent;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.AnalysisContent;

[Protocol(TestProtocols.Admin)]
public sealed class AnalysisContentServiceTests
{
    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnalysisContentJsonContexts_OmittedRasterSources_PreserveEmptyDefault(bool persistenceContext)
    {
        var document = JsonNode.Parse(JsonSerializer.Serialize(
            CreateReferenceRasterPackage(), AnalysisContentApiJsonContext.Default.AnalysisPackageContent))!;
        Assert.True(document["plan"]!["steps"]![0]!.AsObject().Remove("rasterSources"));

        var context = persistenceContext
            ? Honua.Core.Features.AnalysisContent.AnalysisContentJsonContext.Default.AnalysisPackageContent
            : AnalysisContentApiJsonContext.Default.AnalysisPackageContent;
        var package = JsonSerializer.Deserialize(document.ToJsonString(), context)!;

        Assert.Empty(Assert.Single(package.Plan.Steps).RasterSources);
        Assert.Empty(RasterSourcePlanValidator.Validate(package.Plan).Errors);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnalysisContentJsonContexts_ExplicitNullRasterSources_RemainInvalid(bool persistenceContext)
    {
        var document = JsonNode.Parse(JsonSerializer.Serialize(
            CreateReferenceRasterPackage(), AnalysisContentApiJsonContext.Default.AnalysisPackageContent))!;
        document["plan"]!["steps"]![0]!["rasterSources"] = null;

        var context = persistenceContext
            ? Honua.Core.Features.AnalysisContent.AnalysisContentJsonContext.Default.AnalysisPackageContent
            : AnalysisContentApiJsonContext.Default.AnalysisPackageContent;
        var package = JsonSerializer.Deserialize(document.ToJsonString(), context)!;

        Assert.Null(Assert.Single(package.Plan.Steps).RasterSources);
        Assert.Contains(RasterSourcePlanValidator.Validate(package.Plan).Errors,
            error => error.Code == RasterSourceValidationCodes.InvalidField && error.Field == "rasterSources");
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnalysisContentJsonContexts_NestedRasterDescriptor_RoundTrips(bool persistenceContext)
    {
        var package = CreateReferenceRasterPackage();
        var context = persistenceContext
            ? Honua.Core.Features.AnalysisContent.AnalysisContentJsonContext.Default.AnalysisPackageContent
            : AnalysisContentApiJsonContext.Default.AnalysisPackageContent;
        var json = JsonSerializer.Serialize(package, context);
        var roundTrip = JsonSerializer.Deserialize(json, context);

        var descriptor = Assert.Single(Assert.Single(roundTrip!.Plan.Steps).RasterSources).Value;
        Assert.IsType<ObjectStoreCogRasterSourceDescriptor>(descriptor);
    }

    [UnitTest]
    public void AnalysisContentApiJsonContext_SourceTypeAfterDescriptorProperties_IsAccepted()
    {
        var document = JsonNode.Parse(JsonSerializer.Serialize(
            CreateReferenceRasterPackage(), AnalysisContentApiJsonContext.Default.AnalysisPackageContent))!;
        var source = document["plan"]!["steps"]![0]!["rasterSources"]!["source"]!.AsObject();
        var sourceType = source["sourceType"]!.GetValue<string>();
        Assert.True(source.Remove("sourceType"));
        source["sourceType"] = sourceType;

        var roundTrip = JsonSerializer.Deserialize(
            document.ToJsonString(), AnalysisContentApiJsonContext.Default.AnalysisPackageContent);

        var descriptor = Assert.Single(Assert.Single(roundTrip!.Plan.Steps).RasterSources).Value;
        Assert.IsType<ObjectStoreCogRasterSourceDescriptor>(descriptor);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task CreateItemAsync_InlineRasterPackage_RejectsBeforeStorePersistence()
    {
        var store = Substitute.For<IAnalysisContentStore>();
        var sut = new AnalysisContentService(
            store,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            Substitute.For<IGeoprocessingJobService>(),
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

        var exception = await Assert.ThrowsAsync<AnalysisContentValidationException>(() =>
            sut.CreateItemAsync(
                new CreateAnalysisContentItemCommand(
                    AnalysisContentKind.AnalysisPackage,
                    "inline-raster",
                    null,
                    null,
                    CreateInlineRasterPackage()),
                Principal(),
                CancellationToken.None));

        Assert.Equal("analysis.content.analysisPackage.rasterSource.inlineNotPersistable", exception.Code);
        await store.DidNotReceive().CreateItemAsync(
            Arg.Any<AnalysisContentItem>(), Arg.Any<AnalysisContentVersion>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task CreateItemAsync_MalformedSavedQueryFilter_IsRejectedBeforeStorePersistence()
    {
        var store = Substitute.For<IAnalysisContentStore>();
        var sut = new AnalysisContentService(
            store,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            Substitute.For<IGeoprocessingJobService>(),
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

        var exception = await Assert.ThrowsAsync<AnalysisContentValidationException>(() =>
            sut.CreateItemAsync(
                new CreateAnalysisContentItemCommand(
                    AnalysisContentKind.SavedQuery,
                    "malformed-filter",
                    null,
                    new SavedQueryContent
                    {
                        LayerId = 0,
                        NaturalLanguageQuery = "parcels",
                        FilterPlan = new FilterPlan
                        {
                            Combinator = FilterPlanCombinator.And,
                            Clauses = [new FilterPlanClause { Type = null! }]
                        }
                    },
                    null),
                Principal(),
                CancellationToken.None));

        Assert.Equal("analysis.content.savedQuery.filter.invalid", exception.Code);
        Assert.Equal("/savedQuery/filter", exception.Path);
        await store.DidNotReceive().CreateItemAsync(
            Arg.Any<AnalysisContentItem>(), Arg.Any<AnalysisContentVersion>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task AddVersionAsync_WhenStoreConflicts_RereadsLatestAndCreatesNextVersion()
    {
        var store = new ConflictOnceAnalysisContentStore();
        var sut = new AnalysisContentService(
            store,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            Substitute.For<IGeoprocessingJobService>(),
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

        var result = await sut.AddVersionAsync(
            ConflictOnceAnalysisContentStore.ItemId,
            new CreateAnalysisContentVersionCommand(
                SavedQuery: CreateSavedQuery("after conflict"),
                AnalysisPackage: null,
                BasedOnVersionId: null,
                CreatedFromJobId: null,
                CreatedFromArtifactIds: []),
            new ClaimsPrincipal(new ClaimsIdentity("Test")),
            CancellationToken.None);

        Assert.Equal(2, store.AddVersionAttempts);
        Assert.Equal(3, result.Version.Version);
        Assert.Equal("analysis-content-conflict:v2", result.Version.BasedOnVersionId);
        Assert.Equal(3, result.Item.CurrentVersion);
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobFailureAsync_WithSecretBearingErrorMessage_RedactsMessage()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-secret", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(CreateFailedJob(
                "job-secret",
                "Auth refused: client_secret=topsecret123 rejected by the token endpoint"));
        var sut = CreateService(jobService: jobService);

        var failure = await sut.GetJobFailureAsync("job-secret", Principal(), CancellationToken.None);

        Assert.True(failure.IsTerminal);
        Assert.DoesNotContain("topsecret123", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("client_secret", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WithSecretBearingMetadataValue_RedactsValue()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-logs", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(CreateFailedJob("job-logs", "validation failed"));
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync("job-logs", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Error,
                        Message = "token exchange failed",
                        // Secret-bearing value under a non-sensitive key.
                        Metadata = new Dictionary<string, string> { ["detail"] = "api_key=abc123xyz" }
                    }
                ],
                TotalCount = 1
            });
        var sut = CreateService(jobService: jobService, logStores: [logStore]);

        var logs = await sut.GetJobLogsAsync("job-logs", 50, Principal(), CancellationToken.None);

        var entry = Assert.Single(logs.Entries);
        Assert.DoesNotContain("token exchange failed", entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(entry.Metadata);
        Assert.DoesNotContain("abc123xyz", entry.Metadata!["detail"], StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WhenJobNotFound_PropagatesNotFoundWithoutReadingLogs()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("missing", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Throws(new GeoprocessingNotFoundException("Job 'missing' not found."));
        var logStore = Substitute.For<IExecutionLogStore>();
        var sut = CreateService(jobService: jobService, logStores: [logStore]);

        await Assert.ThrowsAsync<GeoprocessingNotFoundException>(
            () => sut.GetJobLogsAsync("missing", null, Principal(), CancellationToken.None));

        await logStore.DidNotReceive()
            .TailAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WhenLogStoreUnavailable_ThrowsStoreUnavailable()
    {
        // A transient PostgreSQL log store outage must surface as the documented retryable 503
        // (AnalysisContentStoreUnavailableException), not a generic 500.
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-logs", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(CreateFailedJob("job-logs", "validation failed"));
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync("job-logs", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Throws(new TransientDbException());
        var sut = CreateService(jobService: jobService, logStores: [logStore]);

        await Assert.ThrowsAsync<AnalysisContentStoreUnavailableException>(
            () => sut.GetJobLogsAsync("job-logs", 50, Principal(), CancellationToken.None));
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WhenJobStoreUnavailable_ThrowsStoreUnavailable()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-logs", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Throws(new ServiceUnavailableException("job store unavailable"));
        var logStore = Substitute.For<IExecutionLogStore>();
        var sut = CreateService(jobService: jobService, logStores: [logStore]);

        await Assert.ThrowsAsync<AnalysisContentStoreUnavailableException>(
            () => sut.GetJobLogsAsync("job-logs", 50, Principal(), CancellationToken.None));

        // The job resolve failed, so the log store must not be read.
        await logStore.DidNotReceive()
            .TailAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobFailureAsync_WhenJobStoreUnavailable_ThrowsStoreUnavailable()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-failure", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Throws(new TransientDbException());
        var sut = CreateService(jobService: jobService);

        await Assert.ThrowsAsync<AnalysisContentStoreUnavailableException>(
            () => sut.GetJobFailureAsync("job-failure", Principal(), CancellationToken.None));
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobFailureAsync_WhenAuthorizationBackendUnavailable_ThrowsStoreUnavailable()
    {
        // 28P01 is not transient, but it is an infrastructure outage the content store also
        // reports as 503; the job path must classify it the same way.
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-failure", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Throws(new FakeDbException(sqlState: "28P01"));
        var sut = CreateService(jobService: jobService);

        await Assert.ThrowsAsync<AnalysisContentStoreUnavailableException>(
            () => sut.GetJobFailureAsync("job-failure", Principal(), CancellationToken.None));
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobFailureAsync_WhenJobStoreRaisesNonTransientDbError_Propagates()
    {
        // A non-transient database error is a defect, not an outage: it must not be
        // reported to the caller as a retryable 503.
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-failure", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Throws(new FakeDbException(sqlState: "42P01"));
        var sut = CreateService(jobService: jobService);

        await Assert.ThrowsAsync<FakeDbException>(
            () => sut.GetJobFailureAsync("job-failure", Principal(), CancellationToken.None));
    }

    [UnitTest]
    [Operation(Operations.JobStatus)]
    public async Task GetJobLogsAsync_WithSecretBearingMetadataKey_DropsEntireEntry()
    {
        // The value is opaque (no secret marker), so value-only inspection cannot catch it; the
        // sensitive key name must drop the entry while non-sensitive keys are preserved.
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.GetJobAsync("job-logs", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(CreateFailedJob("job-logs", "validation failed"));
        var logStore = Substitute.For<IExecutionLogStore>();
        logStore.TailAsync("job-logs", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionLogTail
            {
                Items =
                [
                    new ExecutionLogEntry
                    {
                        Timestamp = DateTimeOffset.UtcNow,
                        Level = ExecutionLogLevel.Error,
                        Message = "request rejected",
                        Metadata = new Dictionary<string, string>
                        {
                            ["token"] = "abc123xyz",
                            ["apiKey"] = "opaque-value",
                            ["region"] = "us-west-2"
                        }
                    }
                ],
                TotalCount = 1
            });
        var sut = CreateService(jobService: jobService, logStores: [logStore]);

        var logs = await sut.GetJobLogsAsync("job-logs", 50, Principal(), CancellationToken.None);

        var entry = Assert.Single(logs.Entries);
        Assert.NotNull(entry.Metadata);
        Assert.False(entry.Metadata!.ContainsKey("token"));
        Assert.False(entry.Metadata.ContainsKey("apiKey"));
        Assert.DoesNotContain(
            "abc123xyz",
            string.Join("|", entry.Metadata.Values),
            StringComparison.OrdinalIgnoreCase);
        // Non-sensitive metadata still passes through.
        Assert.Equal("us-west-2", entry.Metadata["region"]);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task AddAnalysisContent_InMemoryFallbackStore_PersistsAcrossRequestScopes()
    {
        // The in-memory fallback must be a process-wide singleton: an item written in one request
        // scope has to remain visible from a later scope. A scoped-per-instance registration would
        // resolve a fresh empty store and silently lose the item.
        var services = new ServiceCollection();
        services.AddAnalysisContent(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();

        const string itemId = "analysis-content-scope-test";
        var item = new AnalysisContentItem
        {
            ItemId = itemId,
            Kind = AnalysisContentKind.SavedQuery,
            Name = "scope-test",
            CurrentVersion = 1,
            CurrentVersionId = $"{itemId}:v1",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var version = new AnalysisContentVersion
        {
            VersionId = $"{itemId}:v1",
            ItemId = itemId,
            Version = 1,
            Kind = AnalysisContentKind.SavedQuery,
            SavedQuery = CreateSavedQuery("scope-test"),
            ContentHash = "hash-1",
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using (var writeScope = provider.CreateAsyncScope())
        {
            var store = writeScope.ServiceProvider.GetRequiredService<IAnalysisContentStore>();
            await store.CreateItemAsync(item, version, CancellationToken.None);
        }

        await using (var readScope = provider.CreateAsyncScope())
        {
            var store = readScope.ServiceProvider.GetRequiredService<IAnalysisContentStore>();
            var resolved = await store.GetItemAsync(itemId, CancellationToken.None);
            Assert.NotNull(resolved);
            Assert.Equal(itemId, resolved!.ItemId);
        }
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task InMemoryStore_DirectInlineRasterWrite_IsRejectedAtPersistenceBoundary()
    {
        var services = new ServiceCollection();
        services.AddAnalysisContent(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAnalysisContentStore>();
        var now = DateTimeOffset.UtcNow;
        var item = new AnalysisContentItem
        {
            ItemId = "analysis-content-inline-direct",
            Kind = AnalysisContentKind.AnalysisPackage,
            Name = "inline-direct",
            CurrentVersion = 1,
            CurrentVersionId = "analysis-content-inline-direct:v1",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var version = new AnalysisContentVersion
        {
            VersionId = item.CurrentVersionId,
            ItemId = item.ItemId,
            Version = 1,
            Kind = item.Kind,
            AnalysisPackage = CreateInlineRasterPackage(),
            ContentHash = "not-persisted",
            CreatedAt = now,
        };

        var exception = await Assert.ThrowsAsync<AnalysisContentStoreValidationException>(() =>
            store.CreateItemAsync(item, version, CancellationToken.None));

        Assert.Equal(RasterSourceValidationCodes.InlinePersistenceDenied, exception.Code);
        Assert.Null(await store.GetItemAsync(item.ItemId, CancellationToken.None));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitAnalysisPackageAsync_WhenCallerNotAuthorized_RejectedByCentralSubmitGate()
    {
        // The AnalysisContent run path delegates straight to the shared
        // GeoprocessingJobService.SubmitJobAsync without authorizing first, so the
        // centralized submit-path authorization is what protects it. Wire a
        // real job service whose evaluator forbids Process/Execute and assert the
        // package submission is rejected centrally.
        var authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
        authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Forbidden()));
        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        var executorOptions = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        executorOptions.CurrentValue.Returns(new GeoprocessingExecutorOptions());

        var jobService = new GeoprocessingJobService(
            Substitute.For<IUniversalProgressStore>(),
            Array.Empty<IJobCancellationNotifier>(),
            authEvaluator,
            approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            executorOptions);

        const string itemId = "analysis-package-auth";
        var store = Substitute.For<IAnalysisContentStore>();
        store.GetVersionAsync(itemId, Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(CreatePackageVersion(itemId));

        var sut = new AnalysisContentService(
            store,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            jobService,
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

        await Assert.ThrowsAsync<GeoprocessingAuthorizationException>(
            () => sut.SubmitAnalysisPackageAsync(
                itemId,
                1,
                new RunAnalysisContentVersionCommand(IdempotencyKey: null, Parameters: null),
                Principal(),
                CancellationToken.None));
    }

    [UnitTest]
    [Operation(Operations.ProcessExecution)]
    public async Task Rerun_WithIdempotencyKey_ReusesMintedVersion()
    {
        const string itemId = "rerun-reuse";
        var store = await SeedPackageAsync(itemId);
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => JobFromMetadata(call.Arg<IReadOnlyDictionary<string, string>?>()));
        var sut = CreateService(store, jobs);
        var command = new RerunAnalysisContentVersionCommand(
            "rerun-key",
            RerunOfJobId: null,
            RerunOfResultPackageId: null,
            new Dictionary<string, string> { ["distance"] = "250" });

        var first = await sut.RerunAnalysisPackageAsync(itemId, 1, command, Principal(), CancellationToken.None);
        var second = await sut.RerunAnalysisPackageAsync(itemId, 1, command, Principal(), CancellationToken.None);

        Assert.Equal(2, (await store.ListVersionsAsync(itemId)).Count);
        Assert.Equal(2, first.Version.Version);
        Assert.Equal(first.Version.VersionId, second.Version.VersionId);
        Assert.Equal(
            first.Version.VersionId,
            second.Job.Spec.Parameters[AnalysisContentMetadataKeys.VersionId]);
        await jobs.Received(2).SubmitJobAsync(
            Arg.Any<AnalysisPlan>(),
            "rerun-key",
            Arg.Any<ClaimsPrincipal>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.ProcessExecution)]
    public async Task Rerun_WhenSubmitIsRefused_AbandonsMintedVersion()
    {
        const string itemId = "rerun-abandon";
        var store = await SeedPackageAsync(itemId);
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Throws(new GeoprocessingAdmissionException(
                ExecutionAdmissionOutcome.Denied,
                ExecutionAdmissionDimension.Concurrency,
                "admission.concurrency",
                "denied",
                5));
        var sut = CreateService(store, jobs);
        var before = (await store.ListVersionsAsync(itemId)).Count;

        await Assert.ThrowsAsync<GeoprocessingAdmissionException>(() => sut.RerunAnalysisPackageAsync(
            itemId,
            1,
            new RerunAnalysisContentVersionCommand(
                "rerun-denied",
                null,
                null,
                new Dictionary<string, string> { ["distance"] = "10" }),
            Principal(),
            CancellationToken.None));

        Assert.Equal(before, (await store.ListVersionsAsync(itemId)).Count);
        Assert.Equal(1, (await store.GetItemAsync(itemId))!.CurrentVersion);
    }

    [UnitTest]
    [Operation(Operations.ProcessExecution)]
    public async Task Rerun_WhenSubmitReturnsSourceVersion_AbandonsMintedVersion()
    {
        const string itemId = "rerun-mismatch";
        var store = await SeedPackageAsync(itemId);
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => JobFromMetadata(new Dictionary<string, string>
            {
                [AnalysisContentMetadataKeys.VersionId] = $"{itemId}:v1",
                [AnalysisContentMetadataKeys.Version] = "1"
            }));
        var sut = CreateService(store, jobs);

        var result = await sut.RerunAnalysisPackageAsync(
            itemId,
            1,
            new RerunAnalysisContentVersionCommand(
                "rerun-mismatch-key",
                null,
                null,
                new Dictionary<string, string> { ["distance"] = "5" }),
            Principal(),
            CancellationToken.None);

        Assert.Equal(1, result.Version.Version);
        Assert.Equal($"{itemId}:v1", result.Version.VersionId);
        Assert.Single(await store.ListVersionsAsync(itemId));
        Assert.Equal(1, (await store.GetItemAsync(itemId))!.CurrentVersion);
    }

    private static async Task<InMemoryAnalysisContentStore> SeedPackageAsync(string itemId)
    {
        var now = DateTimeOffset.UtcNow;
        var store = new InMemoryAnalysisContentStore(TimeProvider.System);
        var version = CreatePackageVersion(itemId);
        await store.CreateItemAsync(
            new AnalysisContentItem
            {
                ItemId = itemId,
                Kind = AnalysisContentKind.AnalysisPackage,
                Name = itemId,
                CurrentVersion = version.Version,
                CurrentVersionId = version.VersionId,
                CreatedAt = now,
                UpdatedAt = now
            },
            version);
        return store;
    }

    private static AnalysisContentService CreateService(
        InMemoryAnalysisContentStore store,
        IGeoprocessingJobService jobs)
        => new(
            store,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            jobs,
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

    private static ExecutionJobRecord JobFromMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = "job-rerun",
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test",
                Parameters = metadata is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(metadata, StringComparer.Ordinal)
            }
        };
    }

    private static AnalysisContentVersion CreatePackageVersion(string itemId)
        => new()
        {
            VersionId = $"{itemId}:v1",
            ItemId = itemId,
            Version = 1,
            Kind = AnalysisContentKind.AnalysisPackage,
            AnalysisPackage = new AnalysisPackageContent
            {
                Plan = new AnalysisPlan
                {
                    PlanId = "plan-1",
                    IntentId = "intent-1",
                    Steps =
                    [
                        new AnalysisPlanStep
                        {
                            StepId = "step-1",
                            Kind = AnalysisPlanStepKind.Geoprocess,
                            ProcessId = "geometry.buffer",
                            Inputs = new Dictionary<string, string>
                            {
                                ["wkb"] = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
                                ["srid"] = "4326",
                                ["distance"] = "100"
                            }
                        }
                    ]
                }
            },
            ContentHash = "hash-1",
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static AnalysisContentService CreateService(
        IGeoprocessingJobService? jobService = null,
        IEnumerable<IExecutionLogStore>? logStores = null)
        => new(
            Substitute.For<IAnalysisContentStore>(),
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            jobService ?? Substitute.For<IGeoprocessingJobService>(),
            logStores ?? Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

    private static ClaimsPrincipal Principal() => new(new ClaimsIdentity("Test"));

    private static ExecutionJobRecord CreateFailedJob(string jobId, string errorMessage)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Failed,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            ErrorMessage = errorMessage,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test",
                Parameters = new Dictionary<string, string>()
            }
        };
    }

    private static SavedQueryContent CreateSavedQuery(string query)
        => new()
        {
            LayerId = 0,
            NaturalLanguageQuery = query
        };

    private static AnalysisPackageContent CreateInlineRasterPackage()
        => new()
        {
            Plan = new AnalysisPlan
            {
                PlanId = "plan-inline-raster",
                IntentId = "intent-inline-raster",
                Steps =
                [
                    new AnalysisPlanStep
                    {
                        StepId = "step-1",
                        Kind = AnalysisPlanStepKind.Geoprocess,
                        ProcessId = "raster.reproject",
                        Inputs = new Dictionary<string, string> { ["targetSrid"] = "3857" },
                        RasterSources = new Dictionary<string, RasterSourceDescriptor>
                        {
                            ["source"] = new InlineRasterSourceDescriptor
                            {
                                Version = "inline-v1",
                                Payload = [1, 2, 3, 4],
                                Content = new RasterContentIdentity
                                {
                                    SizeBytes = 4,
                                    MediaType = "image/tiff",
                                    Checksum = new RasterChecksum(
                                        "sha256",
                                        "9f64a747e1b97f131fabb6b447296c9b6f0201e79fb3c5356e6c77e89b6a806a"),
                                },
                                SecurityContext = new RasterSecurityContextReference
                                {
                                    TenantId = "tenant-a",
                                    AuthorizationSnapshotReference = "caller-auth-hint",
                                },
                            },
                        },
                    },
                ],
            },
        };

    private static AnalysisPackageContent CreateReferenceRasterPackage()
    {
        var package = CreateInlineRasterPackage();
        var step = package.Plan.Steps[0] with
        {
            RasterSources = new Dictionary<string, RasterSourceDescriptor>
            {
                ["source"] = new ObjectStoreCogRasterSourceDescriptor
                {
                    Provider = CloudStorageProvider.AwsS3,
                    Version = "object-v1",
                    StoreReference = "imagery-prod",
                    ObjectKey = "tenant/source.tif",
                    Content = new RasterContentIdentity
                    {
                        SizeBytes = 4096,
                        MediaType = "image/tiff",
                        Checksum = new RasterChecksum("sha256", new string('a', 64)),
                    },
                    SecurityContext = new RasterSecurityContextReference
                    {
                        TenantId = "tenant-a",
                        AuthorizationSnapshotReference = "caller-auth-hint",
                    },
                },
            },
        };
        return package with { Plan = package.Plan with { Steps = [step] } };
    }

    private sealed class ConflictOnceAnalysisContentStore : IAnalysisContentStore
    {
        public const string ItemId = "analysis-content-conflict";

        private readonly SortedDictionary<int, AnalysisContentVersion> _versions = new()
        {
            [1] = CreateVersion(1, "initial")
        };

        private AnalysisContentItem _item = new()
        {
            ItemId = ItemId,
            Kind = AnalysisContentKind.SavedQuery,
            Name = "conflict-test",
            CurrentVersion = 1,
            CurrentVersionId = "analysis-content-conflict:v1",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        private bool _conflictPending = true;

        public int AddVersionAttempts { get; private set; }

        public Task<AnalysisContentItem> CreateItemAsync(
            AnalysisContentItem item,
            AnalysisContentVersion version,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AnalysisContentItem?> GetItemAsync(
            string itemId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<AnalysisContentItem?>(string.Equals(itemId, ItemId, StringComparison.Ordinal) ? _item : null);

        public Task<AnalysisContentVersion> AddVersionAsync(
            string itemId,
            AnalysisContentVersion version,
            CancellationToken cancellationToken = default)
        {
            AddVersionAttempts++;
            if (_conflictPending)
            {
                _conflictPending = false;
                StoreVersion(CreateVersion(2, "external"));
                throw new AnalysisContentStoreConflictException("version conflict");
            }

            StoreVersion(version);
            return Task.FromResult(version);
        }

        public Task<AnalysisContentVersion?> GetVersionAsync(
            string itemId,
            int? version = null,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(itemId, ItemId, StringComparison.Ordinal))
            {
                return Task.FromResult<AnalysisContentVersion?>(null);
            }

            var resolved = version.HasValue
                ? _versions.GetValueOrDefault(version.Value)
                : _versions.Last().Value;
            return Task.FromResult(resolved);
        }

        public Task<IReadOnlyList<AnalysisContentVersion>> ListVersionsAsync(
            string itemId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AnalysisContentVersion>>(_versions.Values.ToArray());

        public Task<bool> TryAbandonVersionAsync(
            string itemId,
            int version,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<AnalysisContentItemPage> ListItemsAsync(
            AnalysisContentItemQuery query,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new AnalysisContentItemPage { Items = [_item], TotalCount = 1 });

        public Task<ResultArtifactRecord> UpsertArtifactAsync(
            ResultArtifactRecord artifact,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ResultArtifactRecord?> GetArtifactAsync(
            string artifactId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ResultArtifactRecord>> ListArtifactsForJobAsync(
            string jobId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        private void StoreVersion(AnalysisContentVersion version)
        {
            _versions[version.Version] = version;
            _item = _item with
            {
                CurrentVersion = version.Version,
                CurrentVersionId = version.VersionId,
                UpdatedAt = version.CreatedAt
            };
        }

        private static AnalysisContentVersion CreateVersion(int version, string query)
            => new()
            {
                VersionId = $"analysis-content-conflict:v{version}",
                ItemId = ItemId,
                Version = version,
                Kind = AnalysisContentKind.SavedQuery,
                SavedQuery = CreateSavedQuery(query),
                ContentHash = $"hash-{version}",
                CreatedAt = DateTimeOffset.UtcNow
            };
    }

    private class FakeDbException(string? sqlState = null) : DbException("database unavailable")
    {
        public override string? SqlState { get; } = sqlState;
    }

    private sealed class TransientDbException : FakeDbException
    {
        public override bool IsTransient => true;
    }
}
