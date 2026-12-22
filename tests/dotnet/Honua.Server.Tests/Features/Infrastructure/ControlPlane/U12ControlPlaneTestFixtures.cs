// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Operations;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

internal static class U12ControlPlaneTestFixtures
{
    public const string NewField = "owner_email";

    public static IDeployTargetRegistry CreateTargetRegistry(string targetId, DeployTargetKind kind, string backend)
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

    public sealed class DeploySeed
    {
        public required string OperationId { get; init; }
        public required string TargetId { get; init; }
        public required DeployTargetKind Kind { get; init; }
        public required string Backend { get; init; }
        public required WorkflowOperationStatus Status { get; init; }
    }

    public static WorkflowOperationRecord CreateDeployOperation(DeploySeed seed)
        => new()
        {
            OperationId = seed.OperationId,
            Kind = WorkflowOperationKind.Deploy,
            Status = seed.Status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "in-progress",
            Deploy = new DeployOperationSpec
            {
                TargetId = seed.TargetId,
                TargetKind = seed.Kind,
                Backend = seed.Backend,
                Environment = "prod",
                TargetName = "api",
                DesiredRevision = "sha256:new",
                CurrentRevision = "sha256:old"
            }
        };

    public sealed class RestoreSeed
    {
        public required string RestoreId { get; init; }
        public required string ProposalId { get; init; }
        public required string DesiredChar { get; init; }
        public required string CurrentChar { get; init; }
    }

    public static (WorkflowOperationRecord Restore, DeployExecutionPayload Payload, OperationProposal Proposal) CreateRestoreFixture(RestoreSeed seed)
    {
        var deployId = DeployWorkflowService.CreateOperationId(seed.RestoreId);
        var payload = new DeployExecutionPayload
        {
            TargetId = "prod",
            DesiredRevision = "sha256:" + new string(seed.DesiredChar[0], 64),
            CurrentRevision = "sha256:" + new string(seed.CurrentChar[0], 64)
        };
        var payloadJson = payload.Serialize();
        var hostHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("restored.db"))).ToLowerInvariant();
        var audit = new OperationAuditInfo
        {
            RequestedBy = "alice",
            ApprovedBy = "bob",
            ProposalId = seed.ProposalId,
            OperationInstanceId = "op-inst-" + seed.RestoreId,
            CorrelationId = "corr-" + seed.RestoreId
        };
        var restore = new WorkflowOperationRecord
        {
            OperationId = seed.RestoreId,
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = audit,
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
        var plan = new OperationProposalPlan { Summary = "test restore", ExecutionPayload = payloadJson };
        var proposal = new OperationProposal
        {
            ProposalId = seed.ProposalId,
            Kind = OperationClass.Deploy,
            Status = OperationProposalStatus.Submitted,
            RequestedBy = audit.RequestedBy!,
            ResolvedBy = audit.ApprovedBy,
            ExecutionOperationId = seed.RestoreId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ResolvedAt = DateTimeOffset.UtcNow,
            Plan = plan,
            SealedPlanHash = OperationApprovalPlanSeal.Compute(plan),
            Audit = audit
        };
        return (restore, payload, proposal);
    }

    public static DurableRestoreCompletionVerifier CreatePassingVerifier(string desiredRevision, int schema)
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
        return new DurableRestoreCompletionVerifier(schemaProbe, revisions, customerProbe, audit, secrets,
            Options.Create(new RestoreCellOptions { ConnectionSecretId = "sec-1" }));
    }

    public static WorkflowOperationRecord CreateSucceededChildDeploy(string deployId, string desiredRevision)
        => new()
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
                DesiredRevision = desiredRevision
            }
        };

    public static WorkflowOperationRecord CreateCoordinatedOperation(string operationId)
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
                Container = new CoordinatedReleaseContainerSpec { TargetId = "api", DesiredImage = "sha256:new", CurrentImage = "sha256:old" },
                MetadataPlan = CreateExecutionPlan(),
                Steps = [new CoordinatedReleaseStepState { Step = CoordinatedReleaseStep.ContainerRollout, Status = CoordinatedReleaseStepStatus.Running, IsReversible = true }]
            }
        };

    public static WorkflowOperationRecord CreateMetadataOperation(string operationId, WorkflowOperationStatus status, MetadataReleaseStage stage)
        => new()
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.MetadataRelease,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            MetadataRelease = CreateMetadataContext(1, 2, []) with { CurrentStage = stage }
        };

    public static MetadataReleaseContext CreateMetadataContext(long? priorRevision, long? candidateRevision, IReadOnlyList<MetadataReleaseScriptOperation> owned)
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

    public static MetadataReleaseExecutionPlan CreateExecutionPlan()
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

    public static MetadataV2GraphSnapshot CreateMinimalSnapshot(long revision, string etag)
        => new(new MetadataV2Graph { Revision = revision }, etag, DateTimeOffset.UtcNow);

    public sealed class RecordingWorkflowHarness
    {
        private readonly ConcurrentDictionary<string, WorkflowOperationRecord> _records = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _leases = new(StringComparer.Ordinal);
        private int _unconditionalSetCalls;

        public IWorkflowOperationStore Store { get; }
        public int UnconditionalSetCalls => Volatile.Read(ref _unconditionalSetCalls);
        public Func<Task>? OnBeforeTrySet { get; set; }
        public Func<string, bool>? OnTryAcquireLease { get; set; }
        public Action<string>? OnGet { get; set; }

        public RecordingWorkflowHarness()
        {
            Store = Substitute.For<IWorkflowOperationStore>();
            ConfigureWrites();
            ConfigureReads();
            ConfigureLeases();
        }

        private void ConfigureWrites()
        {
            Store.TryCreateAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(call => _records.TryAdd(call.Arg<WorkflowOperationRecord>().OperationId, call.Arg<WorkflowOperationRecord>() with { Version = 1 }));
            Store.SetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Interlocked.Increment(ref _unconditionalSetCalls);
                    var op = call.Arg<WorkflowOperationRecord>();
                    _records[op.OperationId] = op with { Version = op.Version + 1 };
                    return Task.CompletedTask;
                });
            Store.TrySetAsync(Arg.Any<WorkflowOperationRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    if (OnBeforeTrySet is { } hook) await hook();
                    var op = call.Arg<WorkflowOperationRecord>();
                    while (true)
                    {
                        if (!_records.TryGetValue(op.OperationId, out var current) || current.Version != op.Version) return false;
                        if (_records.TryUpdate(op.OperationId, op with { Version = current.Version + 1 }, current)) return true;
                    }
                });
        }

        private void ConfigureReads()
        {
            Store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var id = call.Arg<string>();
                    OnGet?.Invoke(id);
                    _records.TryGetValue(id, out var record);
                    return record;
                });
            Store.ListActiveAsync(Arg.Any<WorkflowOperationKind?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var kind = call.Arg<WorkflowOperationKind?>();
                    return _records.Values.Where(r => kind is null || r.Kind == kind).ToList();
                });
        }

        private void ConfigureLeases()
        {
            Store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var id = call.ArgAt<string>(0);
                    var owner = call.ArgAt<string>(1);
                    if (OnTryAcquireLease is { } hook && !hook(id)) return false;
                    return _leases.TryAdd(id, owner) || (_leases.TryGetValue(id, out var existing) && existing == owner);
                });
            Store.RenewLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(call => _leases.TryGetValue(call.ArgAt<string>(0), out var existing) && existing == call.ArgAt<string>(1));
            Store.ReleaseLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var id = call.ArgAt<string>(0);
                    var owner = call.ArgAt<string>(1);
                    if (_leases.TryGetValue(id, out var existing) && existing == owner) _leases.TryRemove(id, out _);
                    return Task.CompletedTask;
                });
        }
    }

    public static IExecutionJobStore CreateInMemoryJobStore()
    {
        var jobs = new ConcurrentDictionary<string, ExecutionJobRecord>(StringComparer.Ordinal);
        var store = Substitute.For<IExecutionJobStore>();
        store.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => jobs.TryAdd(call.Arg<ExecutionJobRecord>().OperationId, call.Arg<ExecutionJobRecord>() with { Version = 1 }));
        store.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => jobs.TryGetValue(call.Arg<string>(), out var job) ? job : null);
        store.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var job = call.Arg<ExecutionJobRecord>();
                while (true)
                {
                    if (!jobs.TryGetValue(job.OperationId, out var current) || current.Version != job.Version) return false;
                    if (jobs.TryUpdate(job.OperationId, job with { Version = current.Version + 1 }, current)) return true;
                }
            });
        return store;
    }
}
