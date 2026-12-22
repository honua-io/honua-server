// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class U12ReleaseDeployRestoreRegressionTests
{
    private const string NewField = "owner_email";

    // U12-01: CoordinatedMetadataStepExecutor.RollbackAsync must use CAS retry instead of unconditional SetAsync.
    [UnitTest]
    public async Task CoordinatedMetadataRollbackAsync_ConcurrentAdvance_PreservesMetadataAndUsesCas()
    {
        var store = new RecordingWorkflowStore();
        var childId = "meta-child-1";
        var initial = CreateMetadataOperation(childId, WorkflowOperationStatus.Reconciling, MetadataReleaseStage.MetadataApply) with
        {
            MetadataRelease = CreateMetadataContext(priorRevision: null, candidateRevision: null, owned: [])
        };
        await store.TryCreateAsync(initial);

        var concurrentWriteDone = false;
        store.OnBeforeTrySet = async () =>
        {
            if (concurrentWriteDone)
            {
                return;
            }

            concurrentWriteDone = true;
            var current = (await store.GetAsync(childId))!;
            await store.TrySetAsync(current with
            {
                UpdatedAt = DateTimeOffset.UtcNow,
                MetadataRelease = current.MetadataRelease! with
                {
                    PriorRevision = 7,
                    PriorEtag = "etag-7",
                    CandidateRevision = 8,
                    CandidateEtag = "etag-8",
                    OwnedOperations =
                    [
                        new MetadataReleaseScriptOperation
                        {
                            Kind = MetadataReleaseScriptOperationKind.AddColumn,
                            ResourceSemanticId = "parcels",
                            FieldName = NewField
                        }
                    ]
                }
            });
        };

        var reconciler = Substitute.For<IMetadataReleaseOperationReconciler>();
        var executor = new CoordinatedMetadataStepExecutor(null!, reconciler, [store]);

        await executor.RollbackAsync(childId);

        store.UnconditionalSetCalls.Should().Be(0, "rollback must use optimistic concurrency instead of unconditional SetAsync");
        var stored = (await store.GetAsync(childId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.RollbackRequested);
        stored.MetadataRelease.PriorRevision.Should().Be(7, "concurrently recorded prior revision must not be clobbered");
        stored.MetadataRelease.CandidateRevision.Should().Be(8);
        stored.MetadataRelease.OwnedOperations.Should().ContainSingle(op => op.FieldName == NewField);
        await reconciler.Received(1).ReconcileMetadataReleaseAsync(childId, Arg.Any<CancellationToken>());
    }

    // U12-01: CoordinatedMetadataStepExecutor.RollbackAsync must not overwrite terminal Failed / ManualInterventionRequired child.
    [UnitTest]
    public async Task CoordinatedMetadataRollbackAsync_TerminalChild_DoesNotOverwriteStatus()
    {
        var store = new RecordingWorkflowStore();
        var childId = "meta-child-terminal";
        var terminal = CreateMetadataOperation(childId, WorkflowOperationStatus.ManualInterventionRequired, MetadataReleaseStage.Failed);
        await store.TryCreateAsync(terminal);

        var reconciler = Substitute.For<IMetadataReleaseOperationReconciler>();
        var executor = new CoordinatedMetadataStepExecutor(null!, reconciler, [store]);

        await executor.RollbackAsync(childId);

        var stored = (await store.GetAsync(childId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.ManualInterventionRequired);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.Failed);
        store.UnconditionalSetCalls.Should().Be(0);
    }

    // U12-02: Transient ReleaseCellAsync error after Succeeded commit must not overwrite Succeeded with Failed.
    [UnitTest]
    public async Task DurableRestoreReconcileAsync_ReleaseCellThrowsAfterSucceeded_KeepsSucceeded()
    {
        var store = new RecordingWorkflowStore();
        var proposals = Substitute.For<IOperationProposalStore>();
        var proposalId = "prop-1";
        var restoreId = "restore-1";
        var deployId = DeployWorkflowService.CreateOperationId(restoreId);
        var payload = new DeployExecutionPayload
        {
            TargetId = "prod",
            DesiredRevision = "sha256:" + new string('a', 64),
            CurrentRevision = "sha256:" + new string('b', 64)
        };
        var payloadJson = payload.Serialize();
        var hostHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("restored.db"))).ToLowerInvariant();
        var restore = new WorkflowOperationRecord
        {
            OperationId = restoreId,
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "alice",
                ApprovedBy = "bob",
                ProposalId = proposalId,
                OperationInstanceId = "op-inst-1",
                CorrelationId = "corr-1"
            },
            PreMigrationRestore = new PreMigrationRestoreContext
            {
                Phase = "awaiting-deploy",
                DeployOperationId = deployId,
                ApprovedBy = "bob",
                ExpectedSchema = 42,
                RestoredHostHash = hostHash,
                Payload = payloadJson
            }
        };
        await store.TryCreateAsync(restore);

        var childDeploy = new WorkflowOperationRecord
        {
            OperationId = deployId,
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Deploy = new DeployOperationSpec
            {
                TargetId = "prod",
                TargetKind = DeployTargetKind.AwsEcs,
                Backend = "aws-ecs-alb",
                Environment = "prod",
                TargetName = "api",
                DesiredRevision = payload.DesiredRevision
            }
        };
        await store.TryCreateAsync(childDeploy);

        var approval = CreateValidResumedProposal(proposalId, restoreId, payloadJson, restore.Audit);
        proposals.GetAsync(proposalId, Arg.Any<CancellationToken>()).Returns(approval);

        var deployService = new DeployWorkflowService(
            Substitute.For<IDeployTargetRegistry>(),
            [store],
            [],
            Substitute.For<IOperatorApprovalEvaluator>(),
            NullLogger<DeployWorkflowService>.Instance);
        var verifier = CreatePassingVerifier(payload.DesiredRevision, 42);

        // Throw a transient error when ReleaseCellAsync tries to acquire the cell-owner lease
        // after Succeeded was already committed.
        var cellLeaseAttempts = 0;
        store.OnTryAcquireLease = key =>
        {
            if (key == RestoreDeployAdmission.CellOwnerId && Interlocked.Increment(ref cellLeaseAttempts) == 1)
            {
                throw new HttpRequestException("transient store outage during cell release");
            }
            return true;
        };

        var audit = Substitute.For<IPreMigrationRestoreAudit>();
        audit.AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>()).Returns(true);
        using var worker = new DurableRestoreWorker(
            store,
            proposals,
            null!,
            new DeployOperationExecutor(deployService),
            verifier,
            audit,
            NullLogger<DurableRestoreWorker>.Instance);

        await worker.ReconcileAsync(restoreId, CancellationToken.None);

        var stored = (await store.GetAsync(restoreId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Succeeded,
            "a transient failure releasing the cell after commit must never overwrite Succeeded with Failed");
    }

    // U12-02: Transient error during awaiting-deploy must not permanently fail the active restore.
    [UnitTest]
    public async Task DurableRestoreReconcileAsync_TransientErrorInAwaitingDeploy_KeepsReconciling()
    {
        var store = new RecordingWorkflowStore();
        var proposals = Substitute.For<IOperationProposalStore>();
        var proposalId = "prop-2";
        var restoreId = "restore-2";
        var deployId = DeployWorkflowService.CreateOperationId(restoreId);
        var payload = new DeployExecutionPayload
        {
            TargetId = "prod",
            DesiredRevision = "sha256:" + new string('c', 64),
            CurrentRevision = "sha256:" + new string('d', 64)
        };
        var payloadJson = payload.Serialize();
        var restore = new WorkflowOperationRecord
        {
            OperationId = restoreId,
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "alice",
                ApprovedBy = "bob",
                ProposalId = proposalId,
                OperationInstanceId = "op-inst-2",
                CorrelationId = "corr-2"
            },
            PreMigrationRestore = new PreMigrationRestoreContext
            {
                Phase = "awaiting-deploy",
                DeployOperationId = deployId,
                ApprovedBy = "bob",
                ExpectedSchema = 42,
                Payload = payloadJson
            }
        };
        await store.TryCreateAsync(restore);

        var approval = CreateValidResumedProposal(proposalId, restoreId, payloadJson, restore.Audit);
        proposals.GetAsync(proposalId, Arg.Any<CancellationToken>()).Returns(approval);

        var deployService = new DeployWorkflowService(
            Substitute.For<IDeployTargetRegistry>(),
            [store],
            [],
            Substitute.For<IOperatorApprovalEvaluator>(),
            NullLogger<DeployWorkflowService>.Instance);

        store.OnGet = id =>
        {
            if (id == deployId)
            {
                throw new HttpRequestException("transient read error");
            }
        };

        using var worker = new DurableRestoreWorker(
            store,
            proposals,
            null!,
            new DeployOperationExecutor(deployService),
            CreatePassingVerifier(payload.DesiredRevision, 42),
            Substitute.For<IPreMigrationRestoreAudit>(),
            NullLogger<DurableRestoreWorker>.Instance);

        await worker.ReconcileAsync(restoreId, CancellationToken.None);

        var stored = (await store.GetAsync(restoreId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling,
            "a transient error while awaiting deploy must be retried, not permanently failed");
    }

    // U12-03: Transient rollback observation (IsTransientFailure) must mark retryable phase instead of clearing it.
    [UnitTest]
    public async Task RequestRollbackAsync_TransientRollbackObservation_MarksRetryableAndKeepsRollbackIntent()
    {
        var store = new RecordingWorkflowStore();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("aws-lambda-gitops");
        backend.TargetKind.Returns(DeployTargetKind.AwsLambda);
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var op = call.Arg<WorkflowOperationRecord>();
                return new DeployObservation
                {
                    Status = op.Status,
                    Message = "Lambda alias rollback failed due to a transient AWS error.",
                    IsTransientFailure = true
                };
            });

        var targetRegistry = CreateTargetRegistry("lambda-prod", DeployTargetKind.AwsLambda, "aws-lambda-gitops");
        var service = new DeployWorkflowService(
            targetRegistry,
            [store],
            [backend],
            Substitute.For<IOperatorApprovalEvaluator>(),
            NullLogger<DeployWorkflowService>.Instance);

        var opRecord = CreateDeployOperation("dep-1", "lambda-prod", DeployTargetKind.AwsLambda, "aws-lambda-gitops", WorkflowOperationStatus.Reconciling);
        await store.TryCreateAsync(opRecord);

        var updated = await service.RequestRollbackAsync(opRecord.OperationId, "alice", "bad deploy");

        updated.Should().NotBeNull();
        updated!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        updated.CurrentPhase.Should().Contain("retry", "transient rollback failure must remain retryable");
        updated.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    // U12-03: Non-rollback status returned from RollbackAsync must never erase RollbackRequested intent.
    [UnitTest]
    public async Task RequestRollbackAsync_NonRollbackStatusReturned_PreservesRollbackRequested()
    {
        var store = new RecordingWorkflowStore();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.RollbackAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation
            {
                Status = WorkflowOperationStatus.Succeeded,
                Message = "Stale forward success"
            });

        var targetRegistry = CreateTargetRegistry("k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes");
        var service = new DeployWorkflowService(
            targetRegistry,
            [store],
            [backend],
            Substitute.For<IOperatorApprovalEvaluator>(),
            NullLogger<DeployWorkflowService>.Instance);

        var opRecord = CreateDeployOperation("dep-2", "k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes", WorkflowOperationStatus.Reconciling);
        await store.TryCreateAsync(opRecord);

        var updated = await service.RequestRollbackAsync(opRecord.OperationId, "alice", "rollback now");

        updated.Should().NotBeNull();
        updated!.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        updated.CompletedAt.Should().BeNull();
        updated.CurrentPhase.Should().Contain("retry");
    }

    // U12-04: BuildObservedRecord must not let stale/forward ObserveAsync status erase RollbackRequested.
    [UnitTest]
    public async Task DeployReconciler_WhenRollbackRequested_IgnoresForwardObserveStatus()
    {
        var store = new RecordingWorkflowStore();
        var backend = Substitute.For<IDeployBackend>();
        backend.BackendName.Returns("honua-gitops-kubernetes");
        backend.TargetKind.Returns(DeployTargetKind.Kubernetes);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new DeployBackendCapabilities { SupportsRollback = true });
        backend.ObserveAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<CancellationToken>())
            .Returns(new DeployObservation
            {
                Status = WorkflowOperationStatus.Succeeded,
                ObservedRevision = "sha256:new",
                Message = "Stale forward observation"
            });

        var targetRegistry = CreateTargetRegistry("k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes");
        var evaluator = Substitute.For<IDeployTelemetrySignalEvaluator>();
        var reconciler = new DeployWorkflowReconciler(
            store,
            targetRegistry,
            [backend],
            evaluator,
            NullLogger<DeployWorkflowReconciler>.Instance);

        var opRecord = CreateDeployOperation("dep-rb", "k8s-prod", DeployTargetKind.Kubernetes, "honua-gitops-kubernetes", WorkflowOperationStatus.RollbackRequested);
        await store.TryCreateAsync(opRecord);

        await reconciler.ReconcileWorkflowOperationAsync(opRecord.OperationId);

        var stored = (await store.GetAsync(opRecord.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.CompletedAt.Should().BeNull();
    }

    // U12-05: Split canary rollout falling back to aggregate Prometheus selector/job must not claim IsCandidateScoped = true.
    [UnitTest]
    public void DeployTelemetryPolicy_SplitRolloutWithAggregateSelectorFallback_IsRejected()
    {
        var spec = new DeployOperationSpec
        {
            TargetId = "ecs-prod",
            TargetKind = DeployTargetKind.AwsEcs,
            Backend = "aws-ecs-alb",
            Environment = "prod",
            TargetName = "api",
            DesiredRevision = "sha256:new",
            Parameters = new Dictionary<string, string>
            {
                ["telemetry.connection"] = "prod-prom",
                ["telemetry.prometheus.selector"] = "app=\"honua\"",
                ["aws.ecs.canary_weight_percentage"] = "10"
            }
        };

        var policy = DeployTelemetryPolicy.Parse(spec);

        policy.Should().NotBeNull();
        policy!.IsCandidateScoped.Should().BeFalse("aggregate selector fallback blends stable and candidate traffic");
        policy.IsValid.Should().BeFalse();
    }

    // U12-06: MetadataReleaseReconciler must defer transient failures instead of escalating to ManualInterventionRequired.
    [UnitTest]
    public async Task MetadataReleaseReconciler_TransientFailure_DefersWithoutManualIntervention()
    {
        var store = new RecordingWorkflowStore();
        var op = CreateMetadataOperation("meta-transient", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.Backup) with
        {
            MetadataRelease = CreateMetadataContext(priorRevision: null, candidateRevision: null, owned: []) with
            {
                CurrentStage = MetadataReleaseStage.Backup
            }
        };
        await store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        activator.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns<Task<MetadataV2GraphSnapshot>>(_ => throw new HttpRequestException("transient network blip"));

        var reconciler = new MetadataReleaseReconciler(
            store,
            Substitute.For<IMetadataReleasePreflightGate>(),
            Substitute.For<IMetadataReleaseScriptExecutor>(),
            Substitute.For<IMetadataReleaseDataJobDispatcher>(),
            activator,
            Substitute.For<IMetadataReleaseSmokeChecker>(),
            NullLogger<MetadataReleaseReconciler>.Instance);

        var act = () => reconciler.ReconcileMetadataReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<HttpRequestException>();

        var stored = (await store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.Backup);
    }

    // U12-06: CoordinatedReleaseReconciler must defer transient failures instead of escalating to ManualInterventionRequired.
    [UnitTest]
    public async Task CoordinatedReleaseReconciler_TransientFailure_DefersWithoutManualIntervention()
    {
        var store = new RecordingWorkflowStore();
        var op = CreateCoordinatedOperation("coord-transient");
        await store.TryCreateAsync(op);

        var container = Substitute.For<ICoordinatedContainerStepExecutor>();
        container.ObserveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<CoordinatedStepResult>>(_ => throw new AggregateException(
                new InvalidOperationException("wrapper"),
                new TimeoutException("inner timeout")));

        var reconciler = new CoordinatedReleaseReconciler(
            store,
            container,
            Substitute.For<ICoordinatedMetadataStepExecutor>(),
            NullLogger<CoordinatedReleaseReconciler>.Instance);

        var act = () => reconciler.ReconcileCoordinatedReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<AggregateException>();

        var stored = (await store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling);
    }

    // U12-07: After a rebase, ServicePublication must dispatch ETL with a distinct operation ID.
    [UnitTest]
    public async Task MetadataReleaseReconciler_ServicePublicationAfterRebase_UsesDistinctEtlOperationId()
    {
        var store = new RecordingWorkflowStore();
        var op = CreateMetadataOperation("meta-rebase", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.ServicePublication) with
        {
            MetadataRelease = CreateMetadataContext(priorRevision: 2, candidateRevision: 3, owned: []) with
            {
                CurrentStage = MetadataReleaseStage.ServicePublication,
                RebaseCount = 1
            }
        };
        await store.TryCreateAsync(op);

        string? capturedDispatchId = null;
        var dispatcher = Substitute.For<IMetadataReleaseDataJobDispatcher>();
        dispatcher.DispatchAndAwaitAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedDispatchId = call.ArgAt<string>(1);
                return true;
            });

        var reconciler = new MetadataReleaseReconciler(
            store,
            Substitute.For<IMetadataReleasePreflightGate>(),
            Substitute.For<IMetadataReleaseScriptExecutor>(),
            dispatcher,
            Substitute.For<IMetadataReleaseActivator>(),
            Substitute.For<IMetadataReleaseSmokeChecker>(),
            NullLogger<MetadataReleaseReconciler>.Instance);

        await reconciler.ReconcileMetadataReleaseAsync(op.OperationId);

        capturedDispatchId.Should().NotBeNull();
        capturedDispatchId.Should().NotBe(op.OperationId, "a rebased attempt must not collide with the prior attempt's ETL job ID");
        capturedDispatchId.Should().Contain("-r1");
    }

    // U12-08: Transient error while polling ETL must defer instead of discarding the candidate and failing the release.
    [UnitTest]
    public async Task MetadataReleaseReconciler_ServicePublicationTransientReadError_DefersWithoutDiscardingCandidate()
    {
        var store = new RecordingWorkflowStore();
        var op = CreateMetadataOperation("meta-etl-transient", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.ServicePublication) with
        {
            MetadataRelease = CreateMetadataContext(priorRevision: 1, candidateRevision: 2, owned: []) with
            {
                CurrentStage = MetadataReleaseStage.ServicePublication
            }
        };
        await store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        var dispatcher = Substitute.For<IMetadataReleaseDataJobDispatcher>();
        dispatcher.DispatchAndAwaitAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new HttpRequestException("transient job store read error"));

        var reconciler = new MetadataReleaseReconciler(
            store,
            Substitute.For<IMetadataReleasePreflightGate>(),
            Substitute.For<IMetadataReleaseScriptExecutor>(),
            dispatcher,
            activator,
            Substitute.For<IMetadataReleaseSmokeChecker>(),
            NullLogger<MetadataReleaseReconciler>.Instance);

        var act = () => reconciler.ReconcileMetadataReleaseAsync(op.OperationId);
        await act.Should().ThrowAsync<HttpRequestException>();

        await activator.DidNotReceive().DiscardAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        var stored = (await store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.ServicePublication);
    }

    // U12-08: Poll timeout in MetadataReleaseDataJobDispatcher must request cancellation on the ETL job before throwing TimeoutException.
    [UnitTest]
    public async Task MetadataReleaseDataJobDispatcher_OnTimeout_RequestsCancellationOnEtlJob()
    {
        var jobStore = new InMemoryExecutionJobStore();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(LocalBatchComputeBackend.BackendId);
        backend.TargetKind.Returns(BatchComputeTargetKind.KubernetesJob);

        var dispatcher = new MetadataReleaseDataJobDispatcher(jobStore, [backend])
        {
            MaxWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1)
        };

        var plan = CreateExecutionPlan() with { DataPopulateWorkloadId = "populate-1" };
        var act = () => dispatcher.DispatchAndAwaitAsync(plan, "meta-timeout");
        await act.Should().ThrowAsync<TimeoutException>();

        var job = await jobStore.GetAsync("metadata-release-etl-meta-timeout");
        job.Should().NotBeNull();
        job!.CancellationRequestedAt.Should().NotBeNull("timed-out ETL job must be cancelled so it cannot continue mutating data");
    }

    // U12-09: Non-transient exception from smokeChecker.RunAsync in Smoke must discard candidate and fail cleanly.
    [UnitTest]
    public async Task MetadataReleaseReconciler_SmokeThrowsNonTransient_AbandonsCandidate()
    {
        var store = new RecordingWorkflowStore();
        var op = CreateMetadataOperation("meta-smoke-throw", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.Smoke) with
        {
            MetadataRelease = CreateMetadataContext(priorRevision: 1, candidateRevision: 2, owned: []) with
            {
                CurrentStage = MetadataReleaseStage.Smoke
            }
        };
        await store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        var smoke = Substitute.For<IMetadataReleaseSmokeChecker>();
        smoke.RunAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<MetadataReleaseSmokeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<MetadataReleaseSmokeResult>>(_ => throw new InvalidOperationException("smoke query crashed"));

        var reconciler = new MetadataReleaseReconciler(
            store,
            Substitute.For<IMetadataReleasePreflightGate>(),
            Substitute.For<IMetadataReleaseScriptExecutor>(),
            Substitute.For<IMetadataReleaseDataJobDispatcher>(),
            activator,
            smoke,
            NullLogger<MetadataReleaseReconciler>.Instance);

        await reconciler.ReconcileMetadataReleaseAsync(op.OperationId);

        await activator.Received(1).DiscardAsync(2, Arg.Any<CancellationToken>());
        var stored = (await store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.Failed);
        stored.MetadataRelease!.Blockers.Should().Contain("metadata-release-candidate-smoke-failed");
    }

    // U12-09: Non-transient exception from smokeChecker.RunAsync in SloWatch must request rollback instead of ManualInterventionRequired.
    [UnitTest]
    public async Task MetadataReleaseReconciler_SloWatchThrowsNonTransient_RequestsRollback()
    {
        var store = new RecordingWorkflowStore();
        var op = CreateMetadataOperation("meta-slo-throw", WorkflowOperationStatus.Reconciling, MetadataReleaseStage.SloWatch) with
        {
            MetadataRelease = CreateMetadataContext(priorRevision: 1, candidateRevision: 2, owned: []) with
            {
                CurrentStage = MetadataReleaseStage.SloWatch,
                ActivatedAt = DateTimeOffset.UtcNow
            }
        };
        await store.TryCreateAsync(op);

        var activator = Substitute.For<IMetadataReleaseActivator>();
        var liveSnapshot = MetadataReleaseReconcilerTestFixtures.CreateMinimalSnapshot(2, "etag-2");
        activator.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(liveSnapshot);

        var smoke = Substitute.For<IMetadataReleaseSmokeChecker>();
        smoke.RunAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<MetadataReleaseSmokeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<MetadataReleaseSmokeResult>>(_ => throw new InvalidOperationException("live smoke crashed"));

        var reconciler = new MetadataReleaseReconciler(
            store,
            Substitute.For<IMetadataReleasePreflightGate>(),
            Substitute.For<IMetadataReleaseScriptExecutor>(),
            Substitute.For<IMetadataReleaseDataJobDispatcher>(),
            activator,
            smoke,
            NullLogger<MetadataReleaseReconciler>.Instance);

        await reconciler.ReconcileMetadataReleaseAsync(op.OperationId);

        var stored = (await store.GetAsync(op.OperationId))!;
        stored.Status.Should().Be(WorkflowOperationStatus.RollbackRequested);
        stored.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.RollbackRequested);
    }

    private static OperationProposal CreateValidResumedProposal(
        string proposalId, string restoreId, string payloadJson, OperationAuditInfo audit)
    {
        var request = new OperationGatewayRequest
        {
            Kind = OperationClass.Deploy,
            RequestedBy = audit.RequestedBy,
            ApprovedBy = audit.ApprovedBy,
            ApprovedProposalId = proposalId,
            OperationInstanceId = audit.OperationInstanceId,
            IdempotencyKey = restoreId,
            CorrelationId = audit.CorrelationId,
            Reason = audit.Reason,
            TenantId = audit.TenantId
        };
        var plan = new OperationProposalPlan
        {
            Summary = "test restore",
            ExecutionPayload = payloadJson
        };
        return new OperationProposal
        {
            ProposalId = proposalId,
            Kind = OperationClass.Deploy,
            Status = OperationProposalStatus.Submitted,
            RequestedBy = audit.RequestedBy!,
            ResolvedBy = audit.ApprovedBy,
            TenantId = audit.TenantId,
            ExecutionOperationId = restoreId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ResolvedAt = DateTimeOffset.UtcNow,
            Plan = plan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(plan),
            Audit = new OperationAuditInfo
            {
                OperationInstanceId = audit.OperationInstanceId,
                RequestedBy = audit.RequestedBy,
                ApprovedBy = audit.ApprovedBy,
                ProposalId = proposalId,
                CorrelationId = audit.CorrelationId
            }
        };
    }

    private static IDeployTargetRegistry CreateTargetRegistry(string targetId, DeployTargetKind kind, string backend)
    {
        var registry = Substitute.For<IDeployTargetRegistry>();
        registry.GetAsync(targetId, Arg.Any<CancellationToken>()).Returns(new DeployTargetDefinition
        {
            TargetId = targetId,
            TargetKind = kind,
            Backend = backend,
            Environment = "prod",
            TargetName = "api"
        });
        return registry;
    }

    private static WorkflowOperationRecord CreateDeployOperation(
        string operationId, string targetId, DeployTargetKind kind, string backend, WorkflowOperationStatus status)
        => new()
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "in-progress",
            Deploy = new DeployOperationSpec
            {
                TargetId = targetId,
                TargetKind = kind,
                Backend = backend,
                Environment = "prod",
                TargetName = "api",
                DesiredRevision = "sha256:new",
                CurrentRevision = "sha256:old"
            }
        };

    private static WorkflowOperationRecord CreateCoordinatedOperation(string operationId)
        => new()
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.CoordinatedRelease,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CoordinatedRelease = new CoordinatedReleaseContext
            {
                PackageId = "pkg-1",
                TargetEnvironment = "prod",
                ContainerOperationId = "dep-child-1",
                CurrentStep = CoordinatedReleaseStep.ContainerRollout,
                Container = new CoordinatedReleaseContainerSpec
                {
                    TargetId = "api",
                    DesiredImage = "sha256:new",
                    CurrentImage = "sha256:old"
                },
                MetadataPlan = CreateExecutionPlan(),
                Steps =
                [
                    new CoordinatedReleaseStepState
                    {
                        Step = CoordinatedReleaseStep.ContainerRollout,
                        Status = CoordinatedReleaseStepStatus.Running,
                        IsReversible = true
                    }
                ]
            }
        };

    private static WorkflowOperationRecord CreateMetadataOperation(
        string operationId, WorkflowOperationStatus status, MetadataReleaseStage stage)
        => new()
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.MetadataRelease,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            MetadataRelease = CreateMetadataContext(priorRevision: 1, candidateRevision: 2, owned: []) with
            {
                CurrentStage = stage
            }
        };

    private static MetadataReleaseContext CreateMetadataContext(
        long? priorRevision, long? candidateRevision, IReadOnlyList<MetadataReleaseScriptOperation> owned)
        => new()
        {
            PackageId = "pkg-1",
            TargetEnvironment = "prod",
            DesiredRevision = "rev-2",
            CurrentStage = MetadataReleaseStage.Backup,
            PriorRevision = priorRevision,
            PriorEtag = priorRevision.HasValue ? $"etag-{priorRevision}" : null,
            CandidateRevision = candidateRevision,
            CandidateEtag = candidateRevision.HasValue ? $"etag-{candidateRevision}" : null,
            OwnedOperations = owned,
            ExecutionPlan = CreateExecutionPlan()
        };

    private static MetadataReleaseExecutionPlan CreateExecutionPlan()
        => new()
        {
            PackageId = "pkg-1",
            TargetEnvironment = "prod",
            ResourceSemanticId = "parcels",
            NewFieldName = NewField,
            Script = new MetadataReleaseScript
            {
                ScriptId = "script-1",
                Reversible = true,
                ForwardOperations =
                [
                    new MetadataReleaseScriptOperation
                    {
                        Kind = MetadataReleaseScriptOperationKind.AddColumn,
                        ResourceSemanticId = "parcels",
                        FieldName = NewField,
                        Nullable = true
                    }
                ]
            }
        };

    private static DurableRestoreCompletionVerifier CreatePassingVerifier(string desiredRevision, int schema)
    {
        var schemaProbe = Substitute.For<IRestoredSchemaProbe>();
        schemaProbe.ProbeAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new SchemaJournalSnapshot(true, [new AppliedSchemaMigration(schema, "expand", schema)]));
        var revisions = Substitute.For<IRevisionSchemaCatalog>();
        revisions.MaxSchema(desiredRevision).Returns(schema);
        var customerProbe = Substitute.For<IServingCustomerProbe>();
        customerProbe.SucceededAsync(Arg.Any<CancellationToken>()).Returns(true);
        var audit = Substitute.For<IPreMigrationRestoreAudit>();
        audit.AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>()).Returns(true);
        var secrets = Substitute.For<IConnectionSecretRetarget>();
        secrets.ReadHostAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("restored.db");
        var options = Options.Create(new RestoreCellOptions { ConnectionSecretId = "sec-1" });
        return new DurableRestoreCompletionVerifier(schemaProbe, revisions, customerProbe, audit, secrets, options);
    }

    private sealed class RecordingWorkflowStore : IWorkflowOperationStore
    {
        private readonly ConcurrentDictionary<string, WorkflowOperationRecord> _records = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _leases = new(StringComparer.Ordinal);
        private int _unconditionalSetCalls;

        public int UnconditionalSetCalls => Volatile.Read(ref _unconditionalSetCalls);
        public Func<Task>? OnBeforeTrySet { get; set; }
        public Func<string, bool>? OnTryAcquireLease { get; set; }
        public Action<string>? OnGet { get; set; }

        public Task<bool> TryCreateAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            var stored = operation with { Version = 1 };
            return Task.FromResult(_records.TryAdd(operation.OperationId, stored));
        }

        public Task SetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _unconditionalSetCalls);
            _records[operation.OperationId] = operation with { Version = operation.Version + 1 };
            return Task.CompletedTask;
        }

        public async Task<bool> TrySetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            if (OnBeforeTrySet is { } hook)
            {
                await hook();
            }

            while (true)
            {
                if (!_records.TryGetValue(operation.OperationId, out var current) || current.Version != operation.Version)
                {
                    return false;
                }

                var next = operation with { Version = current.Version + 1 };
                if (_records.TryUpdate(operation.OperationId, next, current))
                {
                    return true;
                }
            }
        }

        public Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
        {
            OnGet?.Invoke(operationId);
            _records.TryGetValue(operationId, out var record);
            return Task.FromResult(record);
        }

        public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult(_records.Values.FirstOrDefault(r => string.Equals(r.MetadataRelease?.PackageId, packageId, StringComparison.Ordinal)));

        public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(WorkflowOperationKind? kind = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>(_records.Values.Where(r => kind is null || r.Kind == kind).ToList());

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        {
            if (OnTryAcquireLease is { } hook && !hook(operationId))
            {
                return Task.FromResult(false);
            }

            return Task.FromResult(_leases.TryAdd(operationId, ownerId) || _leases.TryGetValue(operationId, out var existing) && existing == ownerId);
        }

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(_leases.TryGetValue(operationId, out var existing) && existing == ownerId);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
        {
            if (_leases.TryGetValue(operationId, out var existing) && existing == ownerId)
            {
                _leases.TryRemove(operationId, out _);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryExecutionJobStore : IExecutionJobStore
    {
        private readonly ConcurrentDictionary<string, ExecutionJobRecord> _jobs = new(StringComparer.Ordinal);

        public Task<bool> TryCreateAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_jobs.TryAdd(job.OperationId, job with { Version = 1 }));

        public Task SetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _jobs[job.OperationId] = job with { Version = job.Version + 1 };
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(ExecutionJobRecord job, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (!_jobs.TryGetValue(job.OperationId, out var current) || current.Version != job.Version)
                {
                    return Task.FromResult(false);
                }

                if (_jobs.TryUpdate(job.OperationId, job with { Version = current.Version + 1 }, current))
                {
                    return Task.FromResult(true);
                }
            }
        }

        public Task<ExecutionJobRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
        {
            _jobs.TryGetValue(operationId, out var job);
            return Task.FromResult(job);
        }

        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(ExecutionJobKind? kind = null, int? limit = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExecutionJobRecord>>(_jobs.Values.Where(j => kind is null || j.Spec.Kind == kind).ToList());

        public Task<ExecutionJobPage> QueryAsync(ExecutionJobQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static class MetadataReleaseReconcilerTestFixtures
    {
        public static MetadataV2GraphSnapshot CreateMinimalSnapshot(long revision, string etag)
            => new(new MetadataV2Graph { Revision = revision }, etag, DateTimeOffset.UtcNow);
    }
}
