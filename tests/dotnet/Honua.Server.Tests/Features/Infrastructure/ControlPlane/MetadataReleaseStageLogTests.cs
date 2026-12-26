// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Trait("Tier", "Fast")]
public sealed class MetadataReleaseStageLogTests
{
    [Fact]
    public async Task DataPopulateFailure_LogsExceptionWithoutLeakingMessage()
    {
        const string secret = "db-secret-etl-detail";
        using var capture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var (workflow, reconciler) = BuildReconciler(
            new ThrowingDataJobDispatcher(new InvalidOperationException(secret)),
            new PassingSmokeChecker(),
            loggerFactory.CreateLogger<MetadataReleaseReconciler>());
        var operation = CreateOperation(MetadataReleaseStage.ServicePublication);
        await workflow.Object.TryCreateAsync(operation);

        await reconciler.ReconcileMetadataReleaseAsync(operation.OperationId);

        var updated = (await workflow.Object.GetAsync(operation.OperationId))!;
        updated.ErrorMessage.Should().Be("Data-populate job failed before activation (InvalidOperationException).");
        updated.ErrorMessage.Should().NotContain(secret);
        capture.Events.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException
            && entry.Exception.Message == secret);
    }

    [Fact]
    public async Task CandidateSmokeException_LogsExceptionWithoutLeakingMessage()
    {
        const string secret = "db-secret-candidate-smoke-detail";
        using var capture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var (workflow, reconciler) = BuildReconciler(
            new NoOpDataJobDispatcher(),
            new ThrowingSmokeChecker(new InvalidOperationException(secret)),
            loggerFactory.CreateLogger<MetadataReleaseReconciler>());
        var operation = CreateOperation(MetadataReleaseStage.Smoke);
        await workflow.Object.TryCreateAsync(operation);

        await reconciler.ReconcileMetadataReleaseAsync(operation.OperationId);

        var updated = (await workflow.Object.GetAsync(operation.OperationId))!;
        updated.ErrorMessage.Should().Be("Candidate smoke check threw InvalidOperationException.");
        updated.ErrorMessage.Should().NotContain(secret);
        capture.Events.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException
            && entry.Exception.Message == secret);
    }

    [Fact]
    public async Task PostActivationSmokeException_LogsExceptionWithoutLeakingMessage()
    {
        const string secret = "db-secret-slo-smoke-detail";
        using var capture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var (workflow, reconciler) = BuildReconciler(
            new NoOpDataJobDispatcher(),
            new ThrowingSmokeChecker(new InvalidOperationException(secret)),
            loggerFactory.CreateLogger<MetadataReleaseReconciler>());
        var operation = CreateOperation(MetadataReleaseStage.SloWatch);
        await workflow.Object.TryCreateAsync(operation);

        await reconciler.ReconcileMetadataReleaseAsync(operation.OperationId);

        var updated = (await workflow.Object.GetAsync(operation.OperationId))!;
        updated.ErrorMessage.Should().Contain("Smoke check threw InvalidOperationException after activation of revision");
        updated.ErrorMessage.Should().NotContain(secret);
        capture.Events.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.Exception is InvalidOperationException
            && entry.Exception.Message == secret);
    }

    private static (Mock<IWorkflowOperationStore> Workflow, MetadataReleaseReconciler Reconciler) BuildReconciler(
        IMetadataReleaseDataJobDispatcher dataJobs,
        IMetadataReleaseSmokeChecker smokeChecker,
        ILogger<MetadataReleaseReconciler> logger)
    {
        var graph = new TestMetadataV2GraphBuilder().WithEnvironment("staging").Build();
        var graphStore = new Mock<IMetadataV2GraphStore>();
        graphStore.Setup(s => s.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MetadataV2GraphSnapshot(graph with { Revision = 1 }, "\"r1\"", DateTimeOffset.UtcNow));
        graphStore.As<IMetadataV2GraphRevisionStager>()
            .Setup(s => s.DiscardStagedAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddSingleton(graphStore.Object);
        services.AddSingleton<IMetadataV2GraphProvider>(Mock.Of<IMetadataV2GraphProvider>());
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IFeatureDataProviderRegistry>(new FeatureDataProviderRegistry([]));
        services.AddSingleton(sp => new FeatureProviderQueryRouter(
            Mock.Of<ISecureConnectionRegistry>(),
            sp.GetRequiredService<IFeatureDataProviderRegistry>(),
            DataProviderNames.Postgis));
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        var workflow = CreateWorkflowStore();
        var reconciler = new MetadataReleaseReconciler(
            workflow.Object,
            Mock.Of<IMetadataReleasePreflightGate>(),
            new MetadataReleaseScriptExecutor(NullLogger<MetadataReleaseScriptExecutor>.Instance),
            dataJobs,
            new MetadataReleaseActivator(scopeFactory),
            smokeChecker,
            logger);
        return (workflow, reconciler);
    }

    private static Mock<IWorkflowOperationStore> CreateWorkflowStore()
    {
        var operations = new Dictionary<string, WorkflowOperationRecord>(StringComparer.Ordinal);
        var store = new Mock<IWorkflowOperationStore>();
        store.Setup(s => s.TryAcquireLeaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        store.Setup(s => s.RenewLeaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        store.Setup(s => s.TryCreateAsync(It.IsAny<WorkflowOperationRecord>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkflowOperationRecord op, TimeSpan? _, CancellationToken _) => operations.TryAdd(op.OperationId, op));
        store.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => operations.GetValueOrDefault(id));
        store.Setup(s => s.TrySetAsync(It.IsAny<WorkflowOperationRecord>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkflowOperationRecord op, TimeSpan? _, CancellationToken _) =>
            {
                operations[op.OperationId] = op;
                return true;
            });
        return store;
    }

    private static MetadataReleaseExecutionPlan CreatePlan()
        => new()
        {
            PackageId = "pkg-log-test",
            TargetEnvironment = "staging",
            ResourceSemanticId = "parcels",
            NewFieldName = "owner_email",
            Script = new MetadataReleaseScript
            {
                ScriptId = "add-owner-email",
                ForwardOperations =
                [
                    new MetadataReleaseScriptOperation
                    {
                        Kind = MetadataReleaseScriptOperationKind.AddColumn,
                        ResourceSemanticId = "parcels",
                        FieldName = "owner_email",
                        FieldType = "String",
                        Nullable = true,
                    },
                ],
                InverseOperations =
                [
                    new MetadataReleaseScriptOperation
                    {
                        Kind = MetadataReleaseScriptOperationKind.DropColumn,
                        ResourceSemanticId = "parcels",
                        FieldName = "owner_email",
                    },
                ],
            },
        };

    private static WorkflowOperationRecord CreateOperation(MetadataReleaseStage stage)
    {
        var now = DateTimeOffset.UtcNow;
        var plan = CreatePlan();
        return new WorkflowOperationRecord
        {
            OperationId = $"metadata-release-log-{Guid.NewGuid():N}",
            Kind = WorkflowOperationKind.MetadataRelease,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = stage.ToString(),
            MetadataRelease = new MetadataReleaseContext
            {
                PackageId = plan.PackageId,
                DesiredRevision = plan.PackageId,
                TargetEnvironment = plan.TargetEnvironment,
                CurrentStage = stage,
                PriorRevision = 1,
                PriorEtag = "\"r1\"",
                CandidateRevision = 2,
                CandidateEtag = "\"r2\"",
                ExecutionPlan = plan,
            },
        };
    }

    private sealed class NoOpDataJobDispatcher : IMetadataReleaseDataJobDispatcher
    {
        public Task<bool> DispatchAndAwaitAsync(
            MetadataReleaseExecutionPlan plan,
            string operationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class ThrowingDataJobDispatcher(Exception failure) : IMetadataReleaseDataJobDispatcher
    {
        public Task<bool> DispatchAndAwaitAsync(
            MetadataReleaseExecutionPlan plan,
            string operationId,
            CancellationToken cancellationToken = default)
            => Task.FromException<bool>(failure);
    }

    private sealed class PassingSmokeChecker : IMetadataReleaseSmokeChecker
    {
        public Task<MetadataReleaseSmokeResult> RunAsync(
            MetadataReleaseExecutionPlan plan,
            MetadataReleaseSmokeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new MetadataReleaseSmokeResult { Passed = true, Message = "ok" });
    }

    private sealed class ThrowingSmokeChecker(Exception failure) : IMetadataReleaseSmokeChecker
    {
        public Task<MetadataReleaseSmokeResult> RunAsync(
            MetadataReleaseExecutionPlan plan,
            MetadataReleaseSmokeRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromException<MetadataReleaseSmokeResult>(failure);
    }
}
