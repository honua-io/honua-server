// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.TestKit.Attributes;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.ControlPlane;

public sealed class DurableRestoreWorkerTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Enqueue_TwoSlotsAndTwoOperationsWithSameKey_UseDistinctReplayableRecords()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in new[] { "slot-a", "slot-b" })
        {
            // Separate installations can have identical target, proposal, instance and caller
            // keys. The durable approval nonce must still identify different restore work.
            var records = new Dictionary<string, WorkflowOperationRecord>(StringComparer.Ordinal);
            var claims = new Dictionary<string, OperationProposal>(StringComparer.Ordinal);
            var store = Substitute.For<IWorkflowOperationStore>();
            store.TryCreateAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(call => records.TryAdd(call.Arg<WorkflowOperationRecord>().OperationId, call.Arg<WorkflowOperationRecord>()));
            store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => records.GetValueOrDefault(call.Arg<string>()));
            var proposals = Substitute.For<IOperationProposalStore>();
            proposals.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => claims.GetValueOrDefault(call.Arg<string>()));
            var queue = new DurableRestoreQueue(store, proposals);
            foreach (var operation in new[] { "first-convergence", "after-rollback" })
            {
                var request = new OperationGatewayRequest
                {
                    Kind = OperationClass.Deploy,
                    RequestedBy = "proposer",
                    ApprovedBy = "approver",
                    ApprovedProposalId = $"proposal-{operation}",
                    OperationInstanceId = $"operation-{operation}",
                    IdempotencyKey = "converge:rc2:compose-local"
                };
                var payload = new DeployExecutionPayload { TargetId = "compose-local", DesiredRevision = "candidate" }.Serialize();
                var claim = new OperationProposal
                {
                    ProposalId = request.ApprovedProposalId,
                    Kind = OperationClass.Deploy,
                    RequestedBy = request.RequestedBy,
                    ResolvedBy = request.ApprovedBy,
                    Status = OperationProposalStatus.Executing,
                    ExecutionOperationId = DurableRestoreQueue.CreateId(),
                    Audit = new OperationAuditInfo { OperationInstanceId = request.OperationInstanceId },
                    Plan = new OperationProposalPlan { Summary = $"Converge {slot}", ExecutionPayload = payload },
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                claims[request.ApprovedProposalId] = claim with
                {
                    SealedPlanHash = Honua.Server.Features.Operations.OperationApprovalPlanSeal.Compute(claim.Plan)
                };
                var id = await queue.EnqueueAsync(request, payload, CancellationToken.None);
                Assert.True(ids.Add(id), "A new approved operation must not reuse another restore record.");
                records[id] = records[id] with
                {
                    Status = WorkflowOperationStatus.Succeeded,
                    PreMigrationRestore = records[id].PreMigrationRestore! with
                    {
                        Payload = new DeployExecutionPayload { TargetId = "compose-local", DesiredRevision = "candidate", CurrentRevision = "rc1" }.Serialize()
                    }
                };
                claims[request.ApprovedProposalId] = claims[request.ApprovedProposalId] with { Status = OperationProposalStatus.Succeeded };
                Assert.Equal(id, await queue.EnqueueAsync(request, payload, CancellationToken.None));
                await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(request,
                    new DeployExecutionPayload { TargetId = "compose-local", DesiredRevision = "other" }.Serialize(), CancellationToken.None));
            }
            Assert.Equal(2, records.Count);
        }
        Assert.Equal(4, ids.Count);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_InterruptedMutation_RecordsFailureWithoutRepeatingIt()
    {
        var harness = new Harness("acting");
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Failed, harness.Restore.Status);
        Assert.Equal(PreMigrationRestoreCodes.RestoreIncomplete, harness.Restore.ErrorMessage);
        await harness.Audit.DidNotReceive().AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ProtectionWindowOpen_WaitsAndThenVerifiesBeforeSuccess()
    {
        var harness = new Harness("awaiting-deploy");
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Reconciling, harness.Restore.Status);
        await harness.Customer.DidNotReceive().SucceededAsync(Arg.Any<CancellationToken>());

        harness.Deployment = harness.Deployment with { Status = WorkflowOperationStatus.Succeeded };
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Succeeded, harness.Restore.Status);
        await harness.Customer.Received(1).SucceededAsync(Arg.Any<CancellationToken>());
        await harness.Audit.Received(1).AppendAsync(Arg.Is<PreMigrationRestoreAuditLine>(line => line.Ok && line.ReadbackComplete), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ChangedDatabaseBinding_FailsWithoutCustomerSuccess()
    {
        var harness = new Harness("awaiting-deploy");
        harness.Deployment = harness.Deployment with { Status = WorkflowOperationStatus.Succeeded };
        harness.Secrets.ReadHostAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("another-db.internal");
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Failed, harness.Restore.Status);
        await harness.Customer.DidNotReceive().SucceededAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ProposalNotDurablySubmitted_DoesNotActuate()
    {
        var harness = new Harness("queued");
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Submitted, harness.Restore.Status);
        await harness.Audit.DidNotReceive().AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_InterruptedBeforeDeploySubmission_FailsClosed()
    {
        var harness = new Harness("awaiting-deploy");
        harness.Deployment = harness.Deployment with { Status = WorkflowOperationStatus.AwaitingApproval };
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Failed, harness.Restore.Status);
        await harness.Customer.DidNotReceive().SucceededAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_AuditFailure_DoesNotReportSuccess()
    {
        var harness = new Harness("awaiting-deploy");
        harness.Deployment = harness.Deployment with { Status = WorkflowOperationStatus.Succeeded };
        harness.Audit.AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>()).Returns(false);
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Failed, harness.Restore.Status);
        Assert.Equal(PreMigrationRestoreCodes.AuditFailed, harness.Restore.ErrorMessage);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Enqueue_MissingDurableApproval_IsRejectedBeforeWriting()
    {
        var store = Substitute.For<IWorkflowOperationStore>();
        var queue = new DurableRestoreQueue(store, Substitute.For<IOperationProposalStore>());
        var request = new OperationGatewayRequest
        {
            Kind = OperationClass.Deploy,
            RequestedBy = "same",
            ApprovedBy = "same",
            ApprovedProposalId = "proposal"
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(request, "{}", CancellationToken.None));
        await store.DidNotReceive().TryCreateAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_PriorImageAppliesCompatibleMigrations_CompletesReadback()
    {
        var harness = new Harness("awaiting-deploy");
        harness.Deployment = harness.Deployment with { Status = WorkflowOperationStatus.Succeeded };
        harness.Revisions.MaxSchema("prior").Returns(141);
        harness.Probe.ProbeAsync("db.internal", Arg.Any<CancellationToken>()).Returns(
            new SchemaJournalSnapshot(true, [new AppliedSchemaMigration(140, "expand", 0), new AppliedSchemaMigration(141, "contract", 0)]));
        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);
        Assert.Equal(WorkflowOperationStatus.Succeeded, harness.Restore.Status);
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_ModernRecovery_RequiresDurableHumanProof(bool validProof)
    {
        using var host = new OperationHumanApprovalTestHost();
        var harness = new Harness("awaiting-deploy");
        var approved = await DeployHumanApprovalReplayTests.CreateApprovedProposalAsync(host, true);
        var proposal = approved with
        {
            ExecutionOperationId = harness.RestoreId,
            Status = OperationProposalStatus.Submitted,
            HumanApproval = validProof ? approved.HumanApproval : null,
        };
        harness.Restore = harness.Restore with
        {
            Audit = new OperationAuditInfo
            {
                ProposalId = proposal.ProposalId,
                OperationInstanceId = proposal.Audit.OperationInstanceId,
                RequestedBy = proposal.RequestedBy,
                TenantId = proposal.TenantId,
            },
            PreMigrationRestore = harness.Restore.PreMigrationRestore! with
            {
                Payload = proposal.Plan.ExecutionPayload!,
                ApprovedBy = proposal.ResolvedBy!,
            },
        };
        harness.Proposals.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        harness.Deployment = harness.Deployment with { Status = WorkflowOperationStatus.Succeeded };

        await harness.Worker.ReconcileAsync(harness.RestoreId, CancellationToken.None);

        Assert.Equal(validProof ? WorkflowOperationStatus.Succeeded : WorkflowOperationStatus.Failed, harness.Restore.Status);
        await harness.Customer.Received(validProof ? 1 : 0).SucceededAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Reconcile_CancellationDuringExecution_LogsDebugWithoutRecordingFailure()
    {
        var logger = new CapturingLogger<DurableRestoreWorker>();
        var harness = new Harness("awaiting-deploy", logger);
        using var cancellation = new CancellationTokenSource();
        harness.Store
            .When(store => store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });

        await harness.Worker.ReconcileAsync(harness.RestoreId, cancellation.Token);

        Assert.Equal(WorkflowOperationStatus.Reconciling, harness.Restore.Status);
        Assert.Contains(logger.Entries, entry => entry.EventId.Id == 9584 && entry.Level == LogLevel.Debug);
        Assert.Contains(logger.Entries, entry => entry.EventId.Id == 9586 && entry.Level == LogLevel.Debug);
        Assert.DoesNotContain(logger.Entries, entry => entry.EventId.Id == 9580);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(EventId EventId, LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((eventId, logLevel, formatter(state, exception)));
    }

    private sealed class Harness
    {
        public string RestoreId => "restore-test";
        public IPreMigrationRestoreAudit Audit { get; } = Substitute.For<IPreMigrationRestoreAudit>();
        public IServingCustomerProbe Customer { get; } = Substitute.For<IServingCustomerProbe>();
        public IConnectionSecretRetarget Secrets { get; } = Substitute.For<IConnectionSecretRetarget>();
        public IWorkflowOperationStore Store { get; }
        public WorkflowOperationRecord Restore { get; set; }
        public IOperationProposalStore Proposals { get; } = Substitute.For<IOperationProposalStore>();
        public WorkflowOperationRecord Deployment { get; set; }
        public DurableRestoreWorker Worker { get; }
        public IRevisionSchemaCatalog Revisions { get; } = Substitute.For<IRevisionSchemaCatalog>();
        public IRestoredSchemaProbe Probe { get; } = Substitute.For<IRestoredSchemaProbe>();

        private OperationProposal CreateLegacyApproval(string payload, string phase)
        {
            var plan = new OperationProposalPlan { Summary = "Claimed restore", ExecutionPayload = payload };
            return new OperationProposal
            {
                ProposalId = "legacy-proposal",
                Kind = OperationClass.Deploy,
                Status = phase == "queued" ? OperationProposalStatus.Executing : OperationProposalStatus.Submitted,
                RequestedBy = "requester",
                ResolvedBy = "approver",
                ExecutionOperationId = RestoreId,
                Plan = plan,
                SealedPlanHash = Honua.Server.Features.Operations.OperationApprovalPlanSeal.Compute(plan),
                CreatedAt = Restore.CreatedAt,
                UpdatedAt = Restore.UpdatedAt,
            };
        }

        public Harness(string phase, ILogger<DurableRestoreWorker>? logger = null)
        {
            const string host = "db.internal";
            var payload = new DeployExecutionPayload { TargetId = "cell", DesiredRevision = "prior", Rollback = true }.Serialize();
            Restore = new WorkflowOperationRecord
            {
                OperationId = RestoreId,
                Kind = WorkflowOperationKind.PreMigrationRestore,
                Status = phase == "queued" ? WorkflowOperationStatus.Submitted : WorkflowOperationStatus.Reconciling,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                PreMigrationRestore = new PreMigrationRestoreContext
                {
                    Payload = payload,
                    Phase = phase,
                    ApprovedBy = "approver",
                    DeployOperationId = "deploy-test",
                    ExpectedSchema = 140,
                    RestoredHostHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(host))).ToLowerInvariant()
                }
            };
            Restore = Restore with
            {
                Audit = new OperationAuditInfo { ProposalId = "legacy-proposal", RequestedBy = "requester" },
            };
            Proposals.GetAsync("legacy-proposal", Arg.Any<CancellationToken>()).Returns(CreateLegacyApproval(payload, phase));
            Deployment = new WorkflowOperationRecord
            {
                OperationId = "deploy-test",
                Kind = WorkflowOperationKind.Deploy,
                Status = WorkflowOperationStatus.Reconciling,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            var store = Substitute.For<IWorkflowOperationStore>();
            Store = store;
            store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
            store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
                call.Arg<string>() == RestoreId ? Restore : Deployment);
            store.TrySetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                Restore = call.Arg<WorkflowOperationRecord>() with { Version = Restore.Version + 1 };
                return true;
            });
            Revisions.MaxSchema("prior").Returns(140);
            Probe.ProbeAsync(host, Arg.Any<CancellationToken>()).Returns(new SchemaJournalSnapshot(true, [new AppliedSchemaMigration(140, "expand", 0)]));
            Secrets.ReadHostAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(host);
            Customer.SucceededAsync(Arg.Any<CancellationToken>()).Returns(true);
            Audit.AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>()).Returns(true);
            var verifier = new DurableRestoreCompletionVerifier(Probe, Revisions, Customer, Audit, Secrets,
                Options.Create(new RestoreCellOptions { ConnectionSecretId = "honua-cert-db" }));
            var workflow = new DeployWorkflowService(Substitute.For<IDeployTargetRegistry>(), [store], [],
                Substitute.For<IOperatorApprovalEvaluator>(), NullLogger<DeployWorkflowService>.Instance);
            Worker = new DurableRestoreWorker(store, Proposals, null!,
                new DeployOperationExecutor(workflow), verifier, Audit, logger ?? NullLogger<DurableRestoreWorker>.Instance);
        }
    }
}
