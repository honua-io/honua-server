// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Middleware;

internal sealed class AuditingFeatureWriter(
    IFeatureWriter inner,
    IAuditLog auditLog,
    FeatureWriteAuditScope scope) : IFeatureWriter
{
    private readonly IFeatureWriter _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly IAuditLog _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
    private readonly IHttpContextAccessor _httpContextAccessor = scope?.HttpContextAccessor
        ?? throw new ArgumentNullException(nameof(scope));
    private readonly Func<AuditPolicyOptions> _policy = scope.Policy ?? throw new ArgumentNullException(nameof(scope));

    private const string CreateAction = "feature.create";

    private bool RecordSingleWrites => _policy().RecordSingleFeatureWrites;

    public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => RecordSingleWrites
            ? WriteAndAuditAsync(new SingleFeatureWrite(CreateAction, layerId, feature), _inner.CreateAsync, cancellationToken)
            : _inner.CreateAsync(layerId, feature, cancellationToken);

    public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => RecordSingleWrites
            ? WriteAndAuditAsync(new SingleFeatureWrite("feature.update", layerId, feature), _inner.UpdateAsync, cancellationToken)
            : _inner.UpdateAsync(layerId, feature, cancellationToken);

    private async Task<Feature> WriteAndAuditAsync(
        SingleFeatureWrite write,
        Func<int, Feature, CancellationToken, Task<Feature>> apply,
        CancellationToken cancellationToken)
    {
        Feature written;
        try
        {
            written = await apply(write.LayerId, write.Feature, cancellationToken).ConfigureAwait(false);
        }
        // Intentional: same rationale as DeleteAsync below — audit the failure broadly
        // before rethrowing unchanged.
        catch
        {
            await RecordAsync(write.Entry(AuditOutcome.Failure, write.Feature.Id), CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // The write is applied: record it even if the caller has gone away.
        await RecordAsync(write.Entry(AuditOutcome.Success, written.Id), CancellationToken.None).ConfigureAwait(false);
        return written;
    }

    public async Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
    {
        var deleted = false;
        try
        {
            deleted = await _inner.DeleteAsync(layerId, featureId, cancellationToken).ConfigureAwait(false);
            await EmitDeleteAsync(layerId, featureId, deleted, cancellationToken).ConfigureAwait(false);
            return deleted;
        }
        // Intentional: catches broadly so a failed delete is always audited (any exception
        // type from the inner writer) before being rethrown unchanged to the caller.
        catch
        {
            await EmitDeleteFailureAsync(layerId, featureId, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<FeatureEditResult> ApplyEditsAsync(
        int layerId,
        FeatureEditBatch editBatch,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _inner.ApplyEditsAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
            await EmitBulkEditAsync(layerId, editBatch, result, cancellationToken).ConfigureAwait(false);
            return result;
        }
        // Intentional: same rationale as DeleteAsync above — audit the failure broadly
        // before rethrowing unchanged.
        catch
        {
            await EmitBulkEditFailureAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    public bool SupportsDurableReceipts => _inner.SupportsDurableReceipts;

    public async Task<FeatureEditApplication> ApplyEditsAsync(
        int layerId,
        FeatureEditBatch editBatch,
        FeatureEditIdempotencyReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var application = await _inner.ApplyEditsAsync(layerId, editBatch, receipt, cancellationToken)
                .ConfigureAwait(false);
            await EmitBulkEditAsync(layerId, editBatch, application.Result, cancellationToken).ConfigureAwait(false);
            return application;
        }
        catch
        {
            await EmitBulkEditFailureAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IFeatureWriterTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
        CancellationToken cancellationToken = default)
    {
        var transaction = await _inner.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
        return new AuditingFeatureWriterTransaction(this, transaction);
    }

    private Task EmitDeleteAsync(int layerId, long featureId, bool deleted, CancellationToken cancellationToken)
        => RecordAsync(
            DeleteEntry(layerId, featureId, deleted ? AuditOutcome.Success : AuditOutcome.Failure),
            cancellationToken);

    private Task EmitDeleteFailureAsync(int layerId, long featureId, CancellationToken cancellationToken)
        => RecordAsync(DeleteEntry(layerId, featureId, AuditOutcome.Failure), cancellationToken);

    private static FeatureAuditEntry DeleteEntry(int layerId, long featureId, AuditOutcome outcome)
        => new("feature.delete", AuditEventType.DataDelete, layerId)
        {
            Outcome = outcome,
            Details = new JsonObject { ["objectId"] = featureId, ["deleted"] = outcome == AuditOutcome.Success },
        };

    private Task EmitBulkEditAsync(
        int layerId,
        FeatureEditBatch editBatch,
        FeatureEditResult result,
        CancellationToken cancellationToken)
    {
        var deleteCount = CountDeletes(editBatch);
        if (!ShouldAuditBatch(editBatch, deleteCount))
        {
            return Task.CompletedTask;
        }

        var details = new JsonObject
        {
            ["created"] = result.CreatedCount,
            ["updated"] = result.UpdatedCount,
            ["deleted"] = result.DeletedCount,
            ["rolledBack"] = result.WasRolledBack,
            ["objectIds"] = FeatureWriteAuditDetails.ObjectIds(editBatch, result.CreatedIds),
        };
        return RecordAsync(
            BatchEntry(layerId, editBatch, deleteCount) with
            {
                Outcome = result.IsSuccess ? AuditOutcome.Success : AuditOutcome.Failure,
                Details = details,
            },
            cancellationToken);
    }

    private Task EmitBulkEditFailureAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken)
    {
        var deleteCount = CountDeletes(editBatch);
        if (!ShouldAuditBatch(editBatch, deleteCount))
        {
            return Task.CompletedTask;
        }

        var details = new JsonObject
        {
            ["error"] = true,
            ["objectIds"] = FeatureWriteAuditDetails.ObjectIds(editBatch, createdIds: []),
        };
        return RecordAsync(BatchEntry(layerId, editBatch, deleteCount) with { Details = details }, cancellationToken);
    }

    // A batch with deletes or more than one operation is always audited. A single create or
    // update is audited only when the operator turned on RecordSingleFeatureWrites.
    private bool ShouldAuditBatch(FeatureEditBatch editBatch, int deleteCount)
        => deleteCount > 0
            || editBatch.TotalOperations > 1
            || (editBatch.TotalOperations == 1 && RecordSingleWrites);

    private static FeatureAuditEntry BatchEntry(int layerId, FeatureEditBatch editBatch, int deleteCount)
    {
        if (deleteCount > 0)
        {
            return new("feature.bulk-edit.delete", AuditEventType.DataDelete, layerId);
        }

        var action = editBatch.TotalOperations > 1 ? "feature.bulk-edit" : "feature.edit";
        var eventType = FeatureWriteAuditDetails.CreatesOnly(editBatch) ? AuditEventType.DataCreate : AuditEventType.DataUpdate;
        return new(action, eventType, layerId);
    }

    private static int CountDeletes(FeatureEditBatch editBatch)
    {
        var direct = editBatch.Deletes.IsDefault ? 0 : editBatch.Deletes.Length;
        var inOps = editBatch.Operations.IsDefault
            ? 0
            : editBatch.Operations.Count(static op => op.Kind == FeatureEditOperationKind.Delete);
        return direct + inOps;
    }

    private async Task RecordAsync(FeatureAuditEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            var context = _httpContextAccessor.HttpContext;
            string actor;
            AuditActorType actorType;
            if (context is not null)
            {
                actor = AuditContextResolver.ResolveActor(context, out actorType);
            }
            else
            {
                // No request scope (e.g. background sync / replica apply). Record
                // the write as a system action rather than dropping the event.
                actor = AuditEvent.AnonymousActor;
                actorType = AuditActorType.System;
            }

            var layer = await FeatureWriteAuditDetails.ResolveLayerAsync(context, entry.LayerId, cancellationToken)
                .ConfigureAwait(false);
            var auditEvent = new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = entry.EventType,
                Actor = actor,
                ActorType = actorType,
                ActorAgent = context is null ? null : AuditContextResolver.ResolveAgent(context),
                ResourceType = "layer",
                ResourceId = layer.ResourceId,
                Action = entry.Action,
                Outcome = entry.Outcome,
                CorrelationId = context is not null
                    ? AuditContextResolver.ResolveCorrelationId(context)
                    : Guid.NewGuid().ToString("D"),
                RemoteIp = context is not null ? AuditContextResolver.ResolveRemoteIp(context) : null,
                UserAgent = context is not null ? AuditContextResolver.ResolveUserAgent(context) : null,
                Details = FeatureWriteAuditDetails.Compose(entry.Details, layer, context?.User),
            };

            await _auditLog.RecordAsync(auditEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // Auditing must never break the edit path. Sinks log their own errors.
        }
    }

    private readonly record struct FeatureAuditEntry(string Action, AuditEventType EventType, int LayerId)
    {
        public AuditOutcome Outcome { get; init; } = AuditOutcome.Failure;

        public JsonObject Details { get; init; } = new();
    }

    private readonly record struct SingleFeatureWrite(string Action, int LayerId, Feature Feature)
    {
        public FeatureAuditEntry Entry(AuditOutcome outcome, long objectId)
            => new(Action, Action == CreateAction ? AuditEventType.DataCreate : AuditEventType.DataUpdate, LayerId)
            {
                Outcome = outcome,
                Details = new JsonObject { ["objectId"] = objectId },
            };
    }

    private sealed class AuditingFeatureWriterTransaction(
        AuditingFeatureWriter owner,
        IFeatureWriterTransaction inner) : IFeatureWriterTransaction
    {
        private readonly List<(int LayerId, FeatureEditBatch Batch, FeatureEditResult Result)> _applied = [];
        private bool _auditFinalized;

        public async Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await inner.ApplyEditsAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
                _applied.Add((layerId, editBatch, result));
                return result;
            }
            catch
            {
                await owner.EmitBulkEditFailureAsync(layerId, editBatch, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        public bool SupportsDurableReceipts => inner.SupportsDurableReceipts;

        public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(
            CancellationToken cancellationToken = default)
            => CommitAndAuditAsync(() => inner.CommitAsync(cancellationToken), cancellationToken);

        public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(
            FeatureWriterTransactionReceipt receipt,
            CancellationToken cancellationToken = default)
            => CommitAndAuditAsync(() => inner.CommitAsync(receipt, cancellationToken), cancellationToken);

        private async Task<FeatureWriterTransactionCommitOutcome> CommitAndAuditAsync(
            Func<Task<FeatureWriterTransactionCommitOutcome>> commit,
            CancellationToken cancellationToken)
        {
            try
            {
                var outcome = await commit().ConfigureAwait(false);
                if (outcome != FeatureWriterTransactionCommitOutcome.Committed)
                {
                    await EmitRollbackFailuresAsync(CancellationToken.None).ConfigureAwait(false);
                    return outcome;
                }

                foreach (var (layerId, batch, result) in _applied)
                {
                    await owner.EmitBulkEditAsync(layerId, batch, result, cancellationToken).ConfigureAwait(false);
                }

                _auditFinalized = true;
                return outcome;
            }
            catch
            {
                await EmitRollbackFailuresAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            await inner.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await EmitRollbackFailuresAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await EmitRollbackFailuresAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task EmitRollbackFailuresAsync(CancellationToken cancellationToken)
        {
            if (_auditFinalized)
            {
                return;
            }

            _auditFinalized = true;
            foreach (var (layerId, batch, _) in _applied)
            {
                await owner.EmitBulkEditFailureAsync(layerId, batch, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
