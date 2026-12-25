// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.ControlPlane;

// A cloud restore whose serving connection is a mutable in-memory secret.
internal sealed class RestoredConnectionFixture : IDisposable
{
    public const string OriginalHost = "original-db.region.internal";
    public const string RestoredHost = "honua-cert-restore-1.region.internal";
    public const string RestoredInstance = "honua-cert-restore-1";
    public const string FailedStep = "The saved step failed.";
    private const int Schema = 42;

    private readonly ReleaseRecoveryTestFixtures.RecordingWorkflowHarness _workflows = new();
    private readonly WorkflowOperationRecord _restore;
    private readonly OperationProposal _proposal;
    private readonly DurableRestoreWorker _worker;

    private RestoredConnectionFixture()
    {
        (_restore, var payload, _proposal) = ReleaseRecoveryTestFixtures.CreateRestoreFixture(
            new ReleaseRecoveryTestFixtures.RestoreSeed { RestoreId = "restore-connection", ProposalId = "prop-connection", DesiredChar = "a", CurrentChar = "b" });
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.GetAsync(_proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(_ => ApprovalMatches ? _proposal : null);
        _worker = CreateWorker(proposals, payload.DesiredRevision);
    }

    public InMemoryConnectionSecret Secrets { get; } = new();

    public IWorkflowOperationStore Store => _workflows.Store;

    public bool ApprovalMatches { get; set; } = true;

    public bool CustomerReadbackSucceeds { get; set; } = true;

    public static Task<RestoredConnectionFixture> AwaitingDatabaseAsync()
        => AwaitingDatabaseAsync(static restore => restore);

    public static Task<RestoredConnectionFixture> AwaitingDatabaseAsync(Func<WorkflowOperationRecord, WorkflowOperationRecord> arrange)
        => CreateAsync(restore => arrange(restore with
        {
            PreMigrationRestore = restore.PreMigrationRestore! with
            {
                Phase = "awaiting-rds",
                DeployOperationId = null,
                RestoredHostHash = null,
                ExpectedSchema = Schema,
                RestoredInstanceId = RestoredInstance,
                RestoredResourceId = "db-resource-1"
            }
        }));

    public static async Task<RestoredConnectionFixture> AwaitingDeployAsync(WorkflowOperationStatus deployStatus)
    {
        var fixture = await CreateAsync(restore => WithChangedConnection(restore with
        {
            PreMigrationRestore = restore.PreMigrationRestore! with { ExpectedSchema = Schema, RestoredInstanceId = RestoredInstance }
        }));
        fixture.Secrets.Host = RestoredHost;
        var deployment = ReleaseRecoveryTestFixtures.CreateSucceededChildDeploy(fixture._restore.PreMigrationRestore!.DeployOperationId!, "prior");
        await fixture.Store.TryCreateAsync(deployment with { Status = deployStatus });
        return fixture;
    }

    public static Task<RestoredConnectionFixture> ReturningAsync()
        => ReturningAsync(static restore => restore);

    public static async Task<RestoredConnectionFixture> ReturningAsync(Func<WorkflowOperationRecord, WorkflowOperationRecord> arrange)
    {
        var fixture = await AwaitingDatabaseAsync(restore => arrange(WithChangedConnection(restore) with
        {
            PreMigrationRestore = WithChangedConnection(restore).PreMigrationRestore! with
            {
                Phase = DurableRestoreWorker.ReturningConnectionPhase,
                FailureCode = PreMigrationRestoreCodes.ProviderFailed,
                FailedStep = FailedStep
            }
        }));
        fixture.Secrets.Host = RestoredHost;
        return fixture;
    }

    public static WorkflowOperationRecord WithChangedConnection(WorkflowOperationRecord restore)
        => restore with
        {
            PreMigrationRestore = restore.PreMigrationRestore! with
            {
                OriginalHost = OriginalHost,
                RestoredHostHash = RestoredDatabaseHost.Hash(RestoredHost)
            }
        };

    public async Task ReconcileAsync(int passes)
    {
        for (var pass = 0; pass < passes; pass++)
        {
            await _worker.ReconcileAsync(_restore.OperationId, CancellationToken.None);
        }
    }

    public async Task<WorkflowOperationRecord> GetRestoreAsync() => (await Store.GetAsync(_restore.OperationId))!;

    public async Task EndDeployAsync(WorkflowOperationStatus status)
    {
        var deployment = (await Store.GetAsync(_restore.PreMigrationRestore!.DeployOperationId!))!;
        await Store.TrySetAsync(deployment with { Status = status });
    }

    public void Dispose() => _worker.Dispose();

    private static async Task<RestoredConnectionFixture> CreateAsync(Func<WorkflowOperationRecord, WorkflowOperationRecord> arrange)
    {
        var fixture = new RestoredConnectionFixture();
        await fixture.Store.TryCreateAsync(arrange(fixture._restore));
        await fixture.Store.TryCreateAsync(new WorkflowOperationRecord
        {
            OperationId = RestoreDeployAdmission.CellOwnerId,
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = fixture._restore.OperationId
        });
        return fixture;
    }

    private DurableRestoreWorker CreateWorker(IOperationProposalStore proposals, string priorRevision)
    {
        var options = Options.Create(new RestoreCellOptions { CellPrefix = "honua-cert-", ConnectionSecretId = "honua-cert-db" });
        var revisions = Substitute.For<IRevisionSchemaCatalog>();
        revisions.MaxSchema(priorRevision).Returns(Schema);
        var databases = Substitute.For<IRdsSnapshotRestore>();
        databases.ObserveAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RdsNewInstance(true, RestoredHost, null));
        var probe = Substitute.For<IRestoredSchemaProbe>();
        probe.ProbeAsync(RestoredHost, Arg.Any<CancellationToken>())
            .Returns(new SchemaJournalSnapshot(true, [new AppliedSchemaMigration(Schema, "expand", 0)]));
        var customer = Substitute.For<IServingCustomerProbe>();
        customer.SucceededAsync(Arg.Any<CancellationToken>()).Returns(_ => CustomerReadbackSucceeds);
        var audit = Substitute.For<IPreMigrationRestoreAudit>();
        audit.AppendAsync(Arg.Any<PreMigrationRestoreAuditLine>(), Arg.Any<CancellationToken>()).Returns(true);
        var deploy = new DeployWorkflowService(Substitute.For<IDeployTargetRegistry>(), [Store], [],
            Substitute.For<IOperatorApprovalEvaluator>(), NullLogger<DeployWorkflowService>.Instance);
        return new DurableRestoreWorker(Store, proposals,
            new PreMigrationRestoreCoordinator(null!, new PreMigrationRestoreExecutionService(revisions, databases, Secrets, probe, customer, audit, options)),
            new DeployOperationExecutor(deploy),
            new DurableRestoreCompletionVerifier(probe, revisions, customer, audit, Secrets, options),
            audit, NullLogger<DurableRestoreWorker>.Instance);
    }
}

internal sealed class InMemoryConnectionSecret : IConnectionSecretRetarget
{
    public string? Host { get; set; } = RestoredConnectionFixture.OriginalHost;

    public List<string> Writes { get; } = [];

    public Exception? ReadError { get; set; }

    public bool RefusesWrites { get; set; }

    public Func<Task> BeforeWrite { get; set; } = static () => Task.CompletedTask;

    // Decides whether the stored change is confirmed to the caller.
    public Func<string, bool> AfterWrite { get; set; } = static _ => true;

    public bool IsConfigured => true;

    public async Task<bool> PointAtAsync(string secretId, string host, CancellationToken cancellationToken)
    {
        if (RefusesWrites)
        {
            return false;
        }

        await BeforeWrite();
        Host = host;
        Writes.Add(host);
        return AfterWrite(host);
    }

    public Task<string?> ReadHostAsync(string secretId, CancellationToken cancellationToken)
        => ReadError is { } error ? Task.FromException<string?>(error) : Task.FromResult(Host);
}
