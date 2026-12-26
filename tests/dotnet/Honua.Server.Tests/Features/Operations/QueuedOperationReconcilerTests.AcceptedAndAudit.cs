// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class QueuedOperationReconcilerAcceptedAndAuditTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task SweepOnceAsync_AbandonedAcceptedOperation_SettlesAsIndeterminateAndAudits()
    {
        var clock = new AdjustableClock(BaseNow);
        var store = new VolatileOperationInstanceStore();
        var accepted = AcceptedHandle(BaseNow - QueuedOperationReconciler.AbandonedAcceptedAge);
        (await store.TryCreateAsync(accepted)).Should().BeTrue();
        var audit = new SequencedAuditLog();
        await using var services = BuildServices(audit);
        using var reconciler = new QueuedOperationReconciler(
            store, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<QueuedOperationReconciler>.Instance);

        await reconciler.SweepOnceAsync();

        var settled = await store.GetAsync(accepted.OperationInstanceId);
        settled!.Status.Should().Be(OperationHandleStatus.Indeterminate);
        settled.AuditId.Should().Be("audit-1");
        settled.PendingReconciliationAudit.Should().BeNull();
        audit.Events.Should().ContainSingle(e => e.Action == "operation.indeterminate");
    }

    [UnitTest]
    public async Task SweepOnceAsync_RunningAcceptedOperation_IsLeftAlone()
    {
        var clock = new AdjustableClock(BaseNow);
        var store = new VolatileOperationInstanceStore();
        var accepted = AcceptedHandle(BaseNow - QueuedOperationReconciler.AbandonedAcceptedAge - TimeSpan.FromHours(2));
        (await store.TryCreateAsync(accepted)).Should().BeTrue();
        var audit = new SequencedAuditLog();
        await using var services = BuildServices(audit);
        using var reconciler = new QueuedOperationReconciler(
            store, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<QueuedOperationReconciler>.Instance)
        {
            IsOperationRunning = id => id == accepted.OperationInstanceId
        };

        await reconciler.SweepOnceAsync();

        (await store.GetAsync(accepted.OperationInstanceId))!.Status.Should().Be(OperationHandleStatus.Accepted);
        audit.Events.Should().BeEmpty();
    }

    [UnitTest]
    public async Task SweepOnceAsync_WhenStateWriteLosesRace_WritesNoAuditRecord()
    {
        var clock = new AdjustableClock(BaseNow);
        var stale = AcceptedHandle(BaseNow - QueuedOperationReconciler.AbandonedAcceptedAge);
        var store = Substitute.For<IOperationInstanceStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.ListActiveAsync(Arg.Any<CancellationToken>()).Returns([stale]);
        store.TrySetAsync(Arg.Any<OperationHandle>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(false);
        var audit = new SequencedAuditLog();
        await using var services = BuildServices(audit);
        using var reconciler = new QueuedOperationReconciler(
            store, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<QueuedOperationReconciler>.Instance);

        await reconciler.SweepOnceAsync();

        audit.Events.Should().BeEmpty();
    }

    [UnitTest]
    public async Task SweepOnceAsync_WhenAuditFails_CommitsStateAndRetriesForADay()
    {
        var clock = new AdjustableClock(BaseNow);
        var store = new VolatileOperationInstanceStore();
        var accepted = AcceptedHandle(BaseNow - QueuedOperationReconciler.AbandonedAcceptedAge);
        (await store.TryCreateAsync(accepted)).Should().BeTrue();
        var audit = new SequencedAuditLog { FailFirstAttempts = 1 };
        await using var services = BuildServices(audit);
        using var reconciler = new QueuedOperationReconciler(
            store, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<QueuedOperationReconciler>.Instance);

        await reconciler.SweepOnceAsync();
        var pending = await store.GetAsync(accepted.OperationInstanceId);
        pending!.Status.Should().Be(OperationHandleStatus.Indeterminate);
        pending.PendingReconciliationAudit.Should().NotBeNull();
        audit.Events.Should().BeEmpty();

        // Still active while audit retry is pending, so the next sweep retries and records once.
        clock.Advance(TimeSpan.FromHours(12));
        await reconciler.SweepOnceAsync();
        var audited = await store.GetAsync(accepted.OperationInstanceId);
        audited!.PendingReconciliationAudit.Should().BeNull();
        audited.AuditId.Should().Be("audit-1");
        audit.Events.Should().ContainSingle(e => e.Action == "operation.indeterminate");
    }

    [UnitTest]
    public async Task SweepOnceAsync_WhenAuditStillFailsAfterOneDay_StopsRetrying()
    {
        var clock = new AdjustableClock(BaseNow);
        var store = new VolatileOperationInstanceStore();
        var accepted = AcceptedHandle(BaseNow - QueuedOperationReconciler.AbandonedAcceptedAge);
        (await store.TryCreateAsync(accepted)).Should().BeTrue();
        var audit = new SequencedAuditLog { FailFirstAttempts = 10 };
        await using var services = BuildServices(audit);
        using var reconciler = new QueuedOperationReconciler(
            store, services.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<QueuedOperationReconciler>.Instance);

        await reconciler.SweepOnceAsync();
        clock.Advance(QueuedOperationReconciler.AuditRetryWindow + TimeSpan.FromMinutes(1));
        await reconciler.SweepOnceAsync();

        var expired = await store.GetAsync(accepted.OperationInstanceId);
        expired!.PendingReconciliationAudit.Should().BeNull();
        audit.Events.Should().BeEmpty();
        (await store.ListActiveAsync()).Should().BeEmpty();
    }

    [UnitTest]
    public async Task ApprovedProposalReconciliation_WhenProposalWriteLosesRace_WritesNoAuditRecord()
    {
        var clock = new AdjustableClock(BaseNow);
        var proposal = new OperationProposal
        {
            ProposalId = "proposal-race",
            OperationId = "control-plane.deploy",
            Kind = OperationClass.Deploy,
            Status = OperationProposalStatus.Submitted,
            Audit = new OperationAuditInfo { OperationInstanceId = "opinst-race", CorrelationId = "corr-race" },
            CreatedAt = BaseNow - TimeSpan.FromHours(2),
            UpdatedAt = BaseNow - TimeSpan.FromHours(2),
        };
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        proposals.TrySetAsync(Arg.Any<OperationProposal>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(false);
        var instances = new VolatileOperationInstanceStore();
        var audit = new SequencedAuditLog();
        await using var services = new ServiceCollection()
            .AddSingleton<IOperationInstanceStore>(instances)
            .AddScoped<IAuditLog>(_ => audit)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var reconciliation = new ApprovedProposalReconciliation(proposals, clock, NullLogger.Instance)
        {
            Services = services
        };

        await reconciliation.ReconcileAsync(proposal.ProposalId, CancellationToken.None);

        audit.Events.Should().BeEmpty();
    }

    [UnitTest]
    public void PostgresOperationProposalStore_IsActive_KeepsEndedProposalWhileAuditRetryIsPending()
    {
        var ended = new OperationProposal
        {
            ProposalId = "proposal-ended",
            OperationId = "control-plane.deploy",
            Kind = OperationClass.Deploy,
            Status = OperationProposalStatus.Succeeded,
            CreatedAt = BaseNow,
            UpdatedAt = BaseNow,
        };
        var withPendingAudit = ended with
        {
            PendingReconciliationAudit = new PendingOperationAudit
            {
                Actor = ApprovedProposalReconciliation.Actor,
                ResourceType = "operation_proposal",
                ResourceId = ended.ProposalId,
                Action = "operation.proposal.reconciled",
                Outcome = AuditOutcome.Success,
                CorrelationId = "corr-1",
                Details = "status=Succeeded",
                OccurredAt = BaseNow,
                RetryUntil = BaseNow + QueuedOperationReconciler.AuditRetryWindow,
            }
        };

        PostgresOperationProposalStore.IsActive(ended).Should().BeFalse();
        PostgresOperationProposalStore.IsActive(withPendingAudit).Should().BeTrue();
        ApprovedProposalReconciliation.Applies(withPendingAudit).Should().BeTrue();
    }

    private static ServiceProvider BuildServices(IAuditLog audit)
        => new ServiceCollection()
            .AddScoped<IAuditLog>(_ => audit)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private static OperationHandle AcceptedHandle(DateTimeOffset updatedAt) => new()
    {
        OperationInstanceId = "opinst-accepted-" + Guid.NewGuid().ToString("N"),
        OperationId = "test.accepted-operation",
        CorrelationId = "corr-accepted",
        Status = OperationHandleStatus.Accepted,
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
    };

    private sealed class AdjustableClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class SequencedAuditLog : IAuditLog
    {
        private int _sequence;

        public int FailFirstAttempts { get; init; }

        public List<AuditEvent> Events { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _sequence) <= FailFirstAttempts)
            {
                return Task.FromResult<string?>(null);
            }

            Events.Add(auditEvent);
            return Task.FromResult<string?>($"audit-{Events.Count}");
        }
    }
}
