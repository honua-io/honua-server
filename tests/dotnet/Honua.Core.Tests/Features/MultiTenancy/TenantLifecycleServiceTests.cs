// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Honua.Core.Features.MultiTenancy.Lifecycle;
using Honua.TestKit.Helpers;

namespace Honua.Core.Tests.Features.MultiTenancy;

public sealed class TenantLifecycleServiceTests
{
    private static readonly TenantLifecycleActor Actor =
        new("operator-1", AuditActorType.UserId, "corr-1");

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task FullLifecycle_CreateSuspendResumeDelete_TransitionsAndAudits()
    {
        var audit = new CapturingAuditLog();
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(audit));

        var created = await service.CreateAsync("acme", "Acme Inc", "pro", Actor);
        created.Outcome.Should().Be(TenantLifecycleOutcome.Created);
        created.Tenant!.Status.Should().Be(TenantStatus.Active);
        created.Tenant.Plan.Should().Be("pro");

        var suspended = await service.SuspendAsync("acme", Actor);
        suspended.Outcome.Should().Be(TenantLifecycleOutcome.Updated);
        suspended.Tenant!.Status.Should().Be(TenantStatus.Suspended);
        suspended.Tenant.SuspendedAt.Should().NotBeNull();

        var resumed = await service.ResumeAsync("acme", Actor);
        resumed.Outcome.Should().Be(TenantLifecycleOutcome.Updated);
        resumed.Tenant!.Status.Should().Be(TenantStatus.Active);
        resumed.Tenant.SuspendedAt.Should().BeNull();

        var deleted = await service.DeleteAsync("acme", Actor);
        deleted.Outcome.Should().Be(TenantLifecycleOutcome.Updated);
        deleted.Tenant!.Status.Should().Be(TenantStatus.Deleted);

        audit.Events.Select(e => e.Action).Should()
            .ContainInOrder("tenant.create", "tenant.suspend", "tenant.resume", "tenant.delete");
        audit.Events.Should().OnlyContain(e => e.ResourceType == "tenant" && e.ResourceId == "acme");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Create_DuplicateTenant_ReturnsConflictAndDoesNotAudit()
    {
        var audit = new CapturingAuditLog();
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(audit));

        await service.CreateAsync("acme", "Acme", null, Actor);
        var second = await service.CreateAsync("acme", "Acme Again", null, Actor);

        second.Outcome.Should().Be(TenantLifecycleOutcome.Conflict);
        audit.Events.Count(e => e.Action == "tenant.create").Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Suspend_NonActiveTenant_ReturnsInvalidTransition()
    {
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(new CapturingAuditLog()));
        await service.CreateAsync("acme", "Acme", null, Actor);
        await service.SuspendAsync("acme", Actor);

        var again = await service.SuspendAsync("acme", Actor);

        again.Outcome.Should().Be(TenantLifecycleOutcome.InvalidTransition);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Resume_ActiveTenant_ReturnsInvalidTransition()
    {
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(new CapturingAuditLog()));
        await service.CreateAsync("acme", "Acme", null, Actor);

        var resume = await service.ResumeAsync("acme", Actor);

        resume.Outcome.Should().Be(TenantLifecycleOutcome.InvalidTransition);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Operations_OnUnknownTenant_ReturnNotFound()
    {
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(new CapturingAuditLog()));

        (await service.SuspendAsync("ghost", Actor)).Outcome.Should().Be(TenantLifecycleOutcome.NotFound);
        (await service.DeleteAsync("ghost", Actor)).Outcome.Should().Be(TenantLifecycleOutcome.NotFound);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("acme")]
    [InlineData("Acme_01")]
    [InlineData("tenant-123_abc")]
    [InlineData("0tenant")]
    public async Task Create_ValidTenantId_Succeeds(string tenantId)
    {
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(new CapturingAuditLog()));

        var result = await service.CreateAsync(tenantId, "Valid", null, Actor);

        result.Outcome.Should().Be(TenantLifecycleOutcome.Created);
        result.Tenant!.TenantId.Should().Be(tenantId);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../etc/passwd")]
    [InlineData("tenant/sub")]
    [InlineData("tenant\\sub")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("t1'; DROP TABLE honua.layers;--")]
    [InlineData("eval3-t\r\nX-Injected: 1")]
    [InlineData("tenant with space")]
    [InlineData("-leading-hyphen")]
    [InlineData("_leading-underscore")]
    public async Task Create_InvalidTenantId_ReturnsInvalidWithoutMutatingCatalogOrAuditing(string tenantId)
    {
        var catalog = new InMemoryCatalog();
        var audit = new CapturingAuditLog();
        var service = new TenantLifecycleService(catalog, new TenantLifecycleAuditTrail(audit));

        var result = await service.CreateAsync(tenantId, "bad", null, Actor);

        result.Outcome.Should().Be(TenantLifecycleOutcome.Invalid);
        (await catalog.ListAsync()).Should().BeEmpty();
        audit.Events.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Create_OverLengthTenantId_ReturnsInvalid()
    {
        var service = new TenantLifecycleService(new InMemoryCatalog(), new TenantLifecycleAuditTrail(new CapturingAuditLog()));

        (await service.CreateAsync(new string('a', TenantLifecycleService.MaxTenantIdLength + 1), "too-long", null, Actor))
            .Outcome.Should().Be(TenantLifecycleOutcome.Invalid);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task LifecycleTransitions_WhenCallerTokenCancelsAfterCatalogCommit_StillRecordsAuditEvent()
    {
        using var createCts = new CancellationTokenSource();
        using var suspendCts = new CancellationTokenSource();
        CancellationTokenSource? activeCts = createCts;
        var catalog = new CancelOnCommitCatalog(new InMemoryCatalog(), () => activeCts?.Cancel());
        var audit = new CancellationHonoringAuditLog();
        var service = new TenantLifecycleService(catalog, new TenantLifecycleAuditTrail(audit));

        var created = await service.CreateAsync("acme", "Acme", "pro", Actor, createCts.Token);
        activeCts = suspendCts;
        var suspended = await service.SuspendAsync("acme", Actor, suspendCts.Token);

        created.Outcome.Should().Be(TenantLifecycleOutcome.Created);
        suspended.Outcome.Should().Be(TenantLifecycleOutcome.Updated);
        audit.Events.Select(e => e.Action).Should().ContainInOrder("tenant.create", "tenant.suspend");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task LifecycleTransitions_WhenTheAuditWriteTimesOut_ReturnTheCommittedChangeAndLogTheLostEvent()
    {
        var clock = new ManualTimeProvider();
        var logger = new RecordingLogger<TenantLifecycleAuditTrail>();
        var service = new TenantLifecycleService(
            new InMemoryCatalog(), new TenantLifecycleAuditTrail(new StalledAuditLog(clock), clock, logger));

        var created = await service.CreateAsync("acme", "Acme", "pro", Actor);
        var suspended = await service.SuspendAsync("acme", Actor);

        created.Outcome.Should().Be(TenantLifecycleOutcome.Created);
        suspended.Outcome.Should().Be(TenantLifecycleOutcome.Updated);
        logger.Messages.Should().HaveCount(2);
        logger.Messages[0].Should().Contain("acme").And.Contain("tenant.create");
        logger.Messages[1].Should().Contain("acme").And.Contain("tenant.suspend");
    }

    private sealed class StalledAuditLog(ManualTimeProvider clock) : IAuditLog
    {
        public async Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return null;
        }
    }

    private sealed class CancelOnCommitCatalog(ITenantCatalog inner, Action onCommit) : ITenantCatalog
    {
        public Task<TenantRecord?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetAsync(tenantId, cancellationToken);

        public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken = default)
            => inner.ListAsync(cancellationToken);

        public async Task<bool> TryAddAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
        {
            var added = await inner.TryAddAsync(tenant, cancellationToken);
            if (added)
            {
                onCommit();
            }

            return added;
        }

        public async Task<TenantRecord?> UpdateAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
        {
            var updated = await inner.UpdateAsync(tenant, cancellationToken);
            if (updated is not null)
            {
                onCommit();
            }

            return updated;
        }
    }

    private sealed class CancellationHonoringAuditLog : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Events.Add(auditEvent);
            return Task.FromResult<string?>("audit-bounded");
        }
    }

    private sealed class InMemoryCatalog : ITenantCatalog
    {
        private readonly ConcurrentDictionary<string, TenantRecord> _tenants =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<TenantRecord?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            _tenants.TryGetValue(tenantId, out var record);
            return Task.FromResult(record);
        }

        public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TenantRecord>>(_tenants.Values.ToList());

        public Task<bool> TryAddAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
            => Task.FromResult(_tenants.TryAdd(tenant.TenantId, tenant));

        public Task<TenantRecord?> UpdateAsync(TenantRecord tenant, CancellationToken cancellationToken = default)
        {
            if (!_tenants.ContainsKey(tenant.TenantId))
            {
                return Task.FromResult<TenantRecord?>(null);
            }

            _tenants[tenant.TenantId] = tenant;
            return Task.FromResult<TenantRecord?>(tenant);
        }
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
    }
}
