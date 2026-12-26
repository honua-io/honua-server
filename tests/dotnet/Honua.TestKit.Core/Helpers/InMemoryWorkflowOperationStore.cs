// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Thread-safe in-memory <see cref="IWorkflowOperationStore"/> for unit and component tests.
/// Supports lease ownership checks with optional deterministic <see cref="TimeProvider"/> expiry,
/// metadata package indexing, retention capture, paging, and succeeded-deploy lookup.
/// </summary>
public sealed class InMemoryWorkflowOperationStore(TimeProvider? timeProvider = null) : IWorkflowOperationStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, WorkflowOperationRecord> _operations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _metadataPackageIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string OwnerId, DateTimeOffset ExpiresAt)> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TimeSpan?> _requestedRetention = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public IReadOnlyDictionary<string, TimeSpan?> RequestedRetention
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, TimeSpan?>(_requestedRetention, StringComparer.Ordinal);
            }
        }
    }

    public Task<bool> TryAcquireLeaseAsync(
        string operationId,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (_leases.TryGetValue(operationId, out var held)
                && held.ExpiresAt > now
                && !string.Equals(held.OwnerId, ownerId, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _leases[operationId] = (ownerId, now.Add(leaseDuration));
            return Task.FromResult(true);
        }
    }

    public Task<bool> RenewLeaseAsync(
        string operationId,
        string ownerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            if (!_leases.TryGetValue(operationId, out var held)
                || held.ExpiresAt <= now
                || !string.Equals(held.OwnerId, ownerId, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _leases[operationId] = (ownerId, now.Add(leaseDuration));
            return Task.FromResult(true);
        }
    }

    public Task ReleaseLeaseAsync(
        string operationId,
        string ownerId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_leases.TryGetValue(operationId, out var held)
                && string.Equals(held.OwnerId, ownerId, StringComparison.Ordinal))
            {
                _leases.Remove(operationId);
            }

            return Task.CompletedTask;
        }
    }

    public Task<bool> TryCreateAsync(
        WorkflowOperationRecord operation,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        lock (_gate)
        {
            if (_operations.ContainsKey(operation.OperationId))
            {
                return Task.FromResult(false);
            }

            _operations[operation.OperationId] = operation;
            _requestedRetention[operation.OperationId] = ttl;
            IndexMetadataReleaseLocked(operation);
            return Task.FromResult(true);
        }
    }

    public Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_operations.TryGetValue(operationId, out var operation) ? operation : null);
        }
    }

    public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_metadataPackageIndex.TryGetValue(packageId, out var operationId)
                && _operations.TryGetValue(operationId, out var operation))
            {
                return Task.FromResult<WorkflowOperationRecord?>(operation);
            }

            return Task.FromResult<WorkflowOperationRecord?>(null);
        }
    }

    public Task SetAsync(
        WorkflowOperationRecord operation,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        lock (_gate)
        {
            _operations[operation.OperationId] = operation;
            _requestedRetention[operation.OperationId] = ttl;
            IndexMetadataReleaseLocked(operation);
            return Task.CompletedTask;
        }
    }

    public Task<bool> TrySetAsync(
        WorkflowOperationRecord operation,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        lock (_gate)
        {
            _operations[operation.OperationId] = operation;
            _requestedRetention[operation.OperationId] = ttl;
            IndexMetadataReleaseLocked(operation);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(
        WorkflowOperationKind? kind = null,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<WorkflowOperationRecord> active = _operations.Values
                .Where(operation => !kind.HasValue || operation.Kind == kind.Value)
                .ToArray();
            return Task.FromResult(active);
        }
    }

    public Task<WorkflowOperationPage> QueryAsync(
        WorkflowOperationQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        lock (_gate)
        {
            var filtered = _operations.Values
                .Where(operation => (!query.Kind.HasValue || operation.Kind == query.Kind.Value)
                    && (!query.Status.HasValue || operation.Status == query.Status.Value))
                .OrderByDescending(operation => operation.CreatedAt)
                .ThenByDescending(operation => operation.OperationId, StringComparer.Ordinal)
                .ToArray();

            var page = Math.Max(1, query.Page);
            var pageSize = query.PageSize <= 0 ? 50 : query.PageSize;
            var skip = (page - 1) * pageSize;
            var items = filtered.Skip(skip).Take(pageSize).ToArray();

            return Task.FromResult(new WorkflowOperationPage
            {
                Items = items,
                Page = page,
                PageSize = pageSize,
                TotalCount = filtered.Length,
                HasMore = skip + items.Length < filtered.Length,
            });
        }
    }

    public Task<WorkflowOperationRecord?> GetMostRecentSucceededDeployByTargetAsync(
        string targetId,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var match = _operations.Values
                .Where(operation => operation.Kind == WorkflowOperationKind.Deploy
                    && operation.Status == WorkflowOperationStatus.Succeeded
                    && string.Equals(operation.Deploy?.TargetId, targetId, StringComparison.Ordinal))
                .OrderByDescending(operation => operation.CompletedAt ?? operation.UpdatedAt)
                .FirstOrDefault();

            return Task.FromResult<WorkflowOperationRecord?>(match);
        }
    }

    public Task<bool?> HasLaterDeployOfTargetAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var targetId = operation.Deploy?.TargetId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return Task.FromResult<bool?>(null);
        }

        lock (_gate)
        {
            var anchor = operation.CompletedAt ?? operation.UpdatedAt;
            var hasLater = _operations.Values.Any(candidate =>
                candidate.Kind == WorkflowOperationKind.Deploy
                && !string.Equals(candidate.OperationId, operation.OperationId, StringComparison.Ordinal)
                && string.Equals(candidate.Deploy?.TargetId, targetId, StringComparison.Ordinal)
                && (candidate.CompletedAt ?? candidate.UpdatedAt) > anchor);

            return Task.FromResult<bool?>(hasLater);
        }
    }

    private void IndexMetadataReleaseLocked(WorkflowOperationRecord operation)
    {
        if (operation.Kind == WorkflowOperationKind.MetadataRelease
            && !string.IsNullOrWhiteSpace(operation.MetadataRelease?.PackageId))
        {
            _metadataPackageIndex[operation.MetadataRelease.PackageId] = operation.OperationId;
        }
    }
}
