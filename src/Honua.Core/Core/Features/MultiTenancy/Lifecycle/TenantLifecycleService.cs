// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;

namespace Honua.Core.Features.MultiTenancy.Lifecycle;

// The audit event is written only after the catalog commit, so the trail does not claim a transition that failed.
public sealed class TenantLifecycleService(
    ITenantCatalog catalog,
    TenantLifecycleAuditTrail auditTrail,
    TimeProvider? timeProvider = null)
{
    public const int MaxTenantIdLength = 128;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public Task<TenantRecord?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => catalog.GetAsync(tenantId, cancellationToken);

    public Task<IReadOnlyList<TenantRecord>> ListAsync(CancellationToken cancellationToken = default)
        => catalog.ListAsync(cancellationToken);

    public async Task<TenantLifecycleResult> CreateAsync(
        string tenantId,
        string displayName,
        string? plan,
        TenantLifecycleActor actor,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidTenantId(tenantId))
        {
            return new TenantLifecycleResult(TenantLifecycleOutcome.Invalid, null, "Invalid tenant id.");
        }

        var now = _timeProvider.GetUtcNow();
        var record = new TenantRecord
        {
            TenantId = tenantId,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? tenantId : displayName,
            Status = TenantStatus.Active,
            Plan = string.IsNullOrWhiteSpace(plan) ? null : plan,
            CreatedAt = now,
            UpdatedAt = now,
            PriorStatus = TenantStatus.Active,
        };

        if (!await catalog.TryAddAsync(record, cancellationToken).ConfigureAwait(false))
        {
            return new TenantLifecycleResult(TenantLifecycleOutcome.Conflict, null, "Tenant already exists.");
        }

        await auditTrail.RecordAsync(actor, record, "tenant.create").ConfigureAwait(false);
        return new TenantLifecycleResult(TenantLifecycleOutcome.Created, record, null);
    }

    public Task<TenantLifecycleResult> SuspendAsync(
        string tenantId,
        TenantLifecycleActor actor,
        CancellationToken cancellationToken = default)
        => TransitionAsync(
            tenantId,
            actor,
            "tenant.suspend",
            current =>
            {
                if (current.Status != TenantStatus.Active)
                {
                    return (null, $"Cannot suspend a tenant in '{current.Status}' state.");
                }

                var now = _timeProvider.GetUtcNow();
                return (current with
                {
                    Status = TenantStatus.Suspended,
                    PriorStatus = current.Status,
                    SuspendedAt = now,
                    UpdatedAt = now,
                }, null);
            },
            cancellationToken);

    public Task<TenantLifecycleResult> ResumeAsync(
        string tenantId,
        TenantLifecycleActor actor,
        CancellationToken cancellationToken = default)
        => TransitionAsync(
            tenantId,
            actor,
            "tenant.resume",
            current =>
            {
                if (current.Status != TenantStatus.Suspended)
                {
                    return (null, $"Cannot resume a tenant in '{current.Status}' state.");
                }

                var now = _timeProvider.GetUtcNow();
                return (current with
                {
                    Status = current.PriorStatus == TenantStatus.Suspended ? TenantStatus.Active : current.PriorStatus,
                    SuspendedAt = null,
                    UpdatedAt = now,
                }, null);
            },
            cancellationToken);

    public Task<TenantLifecycleResult> DeleteAsync(
        string tenantId,
        TenantLifecycleActor actor,
        CancellationToken cancellationToken = default)
        => TransitionAsync(
            tenantId,
            actor,
            "tenant.delete",
            current =>
            {
                if (current.Status == TenantStatus.Deleted)
                {
                    return (null, "Tenant is already deleted.");
                }

                var now = _timeProvider.GetUtcNow();
                return (current with
                {
                    Status = TenantStatus.Deleted,
                    DeletedAt = now,
                    UpdatedAt = now,
                }, null);
            },
            cancellationToken);

    private async Task<TenantLifecycleResult> TransitionAsync(
        string tenantId,
        TenantLifecycleActor actor,
        string action,
        Func<TenantRecord, (TenantRecord? Next, string? Error)> transition,
        CancellationToken cancellationToken)
    {
        if (!IsValidTenantId(tenantId))
        {
            return new TenantLifecycleResult(TenantLifecycleOutcome.Invalid, null, "Invalid tenant id.");
        }

        var current = await catalog.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return new TenantLifecycleResult(TenantLifecycleOutcome.NotFound, null, "Tenant not found.");
        }

        var (next, error) = transition(current);
        if (next is null)
        {
            return new TenantLifecycleResult(TenantLifecycleOutcome.InvalidTransition, current, error);
        }

        var updated = await catalog.UpdateAsync(next, cancellationToken).ConfigureAwait(false);
        if (updated is null)
        {
            // Lost a race with a concurrent delete/update; surface as not found.
            return new TenantLifecycleResult(TenantLifecycleOutcome.NotFound, null, "Tenant not found.");
        }

        await auditTrail.RecordAsync(actor, updated, action).ConfigureAwait(false);
        return new TenantLifecycleResult(TenantLifecycleOutcome.Updated, updated, null);
    }

    public static bool IsValidTenantId(string? tenantId)
    {
        if (string.IsNullOrEmpty(tenantId) || tenantId.Length > MaxTenantIdLength)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(tenantId[0]))
        {
            return false;
        }

        foreach (var ch in tenantId)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
