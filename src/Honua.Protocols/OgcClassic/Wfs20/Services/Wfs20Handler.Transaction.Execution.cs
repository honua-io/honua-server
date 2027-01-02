// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Collaboration;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    internal sealed record WfsPreparedEditRequest
    {
        public PublicationEditStore? EditStore { get; init; }
        public required int LayerId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required ImmutableArray<Wfs20EditOperation> Operations { get; init; }
        public required ImmutableArray<bool> RequestGeometryChangedFlags { get; init; }
        public bool RollbackOnFailure { get; init; }
        public IFeatureWriterTransaction? WriterTransaction { get; init; }
        public string? ServiceName { get; init; }
        public int? PublicLayerId { get; init; }
        public AddressedPublications? Addressed { get; init; }
        public IReadOnlyDictionary<long, Feature>? StoredRows { get; init; }
    }

    // Some stores apply the layer filter to the write as well, so the write names its layer when there is only one.
    internal sealed record AddressedPublications(ILookup<long, MetadataV2Layer> ByRow, MetadataV2Layer? Only);

    internal async Task<FeatureEditResult> ExecutePreparedEditAsync(
        HttpContext context,
        WfsPreparedEditRequest request,
        CancellationToken cancellationToken)
    {
        var (result, _) = await ExecutePreparedEditCoreAsync(context, request, cancellationToken)
            .ConfigureAwait(false);
        return result;
    }

    private async Task<(FeatureEditResult Result, (ProtocolEditGate.Target Target, FeatureEditBatch Batch, FeatureEditResult Result)? DeferredAfterHook)> ExecutePreparedEditCoreAsync(
        HttpContext context,
        WfsPreparedEditRequest request,
        CancellationToken cancellationToken)
    {
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(request.Addressed?.Only);
        var editBatch = await BuildValidatedEditBatchAsync(request, cancellationToken).ConfigureAwait(false);
        var lockRejections = await EvaluateWfsFeatureLocksAsync(context, request, editBatch, cancellationToken)
            .ConfigureAwait(false);
        if (lockRejections.Count > 0)
        {
            if (request.RollbackOnFailure)
            {
                return (FeatureEditGate.RejectedResult(editBatch, lockRejections), null);
            }

            var remainingAfterLocks = FeatureEditGate.WithoutRejected(editBatch, lockRejections);
            if (FeatureEditRows.Enumerate(remainingAfterLocks).Count == 0)
            {
                return (FeatureEditGate.RejectedResult(editBatch, lockRejections), null);
            }

            var unlockedRequest = request with
            {
                RequestGeometryChangedFlags = FilterGeometryChangedFlags(
                    editBatch,
                    request.RequestGeometryChangedFlags,
                    lockRejections)
            };
            var (partialResult, partialAfterHook) = await ExecuteUnlockedEditCoreAsync(
                context, unlockedRequest, remainingAfterLocks, cancellationToken).ConfigureAwait(false);
            return (FeatureEditGate.WithRejectedRows(partialResult, editBatch, lockRejections), partialAfterHook);
        }

        return await ExecuteUnlockedEditCoreAsync(context, request, editBatch, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<FeatureEditHookRejection>> EvaluateWfsFeatureLocksAsync(
        HttpContext context,
        WfsPreparedEditRequest request,
        FeatureEditBatch editBatch,
        CancellationToken cancellationToken)
    {
        var locks = context.RequestServices?.GetService<IFeatureLockService>();
        if (!await FeatureEditLockEnforcement.IsEvaluationRequiredAsync(locks, cancellationToken).ConfigureAwait(false))
        {
            return Array.Empty<FeatureEditHookRejection>();
        }

        var effectiveLayerId = request.PublicLayerId ?? request.LayerId;
        var rejections = new List<FeatureEditHookRejection>();
        foreach (var row in FeatureEditRows.Enumerate(editBatch))
        {
            if (row.Kind is not (FeatureEditOperationKind.Update or FeatureEditOperationKind.Delete)
                || row.ObjectId is not { } objectId)
            {
                continue;
            }

            var operation = row.Kind == FeatureEditOperationKind.Delete ? "delete" : "update";
            var conflict = await FeatureEditLockEnforcement.EvaluateRequestAsync(
                context,
                request.ServiceName,
                effectiveLayerId,
                objectId,
                operation,
                cancellationToken).ConfigureAwait(false);
            if (conflict is not null)
            {
                rejections.Add(new FeatureEditHookRejection(
                    row.Kind,
                    row.Index,
                    FeatureEditLockEnforcement.Describe(conflict)));
            }
        }

        return rejections;
    }

    [RequiresPublishedLayerScope]
    private async Task<(FeatureEditResult Result, (ProtocolEditGate.Target Target, FeatureEditBatch Batch, FeatureEditResult Result)? DeferredAfterHook)> ExecuteUnlockedEditCoreAsync(
        HttpContext context,
        WfsPreparedEditRequest request,
        FeatureEditBatch editBatch,
        CancellationToken cancellationToken)
    {
        var gateTarget = new ProtocolEditGate.Target(context, request.Resource)
        {
            LayerId = request.LayerId,
            Reader = GateReader(request),
            ServiceName = request.ServiceName,
            PublicLayerId = request.PublicLayerId,
            StoredRows = request.StoredRows,
            AlwaysLoadUpdateSnapshots = false,
            FailWholeBatchOnRejection = request.RollbackOnFailure,
        };
        var gate = await ProtocolEditGate.PrepareAsync(gateTarget, editBatch, cancellationToken)
            .ConfigureAwait(false);
        if (gate.Ended is { } ended)
        {
            return (ended, null);
        }

        var result = await WriteGatedEditBatchAsync(context, (request, gate), cancellationToken)
            .ConfigureAwait(false);
        if (request.WriterTransaction is null)
        {
            if (!result.WasRolledBack)
            {
                await ProtocolEditGate.RunAfterAsync(gateTarget, gate.Batch, result).ConfigureAwait(false);
            }

            return (result, null);
        }

        return (result, result.WasRolledBack ? null : (gateTarget, gate.Batch, result));
    }

    private async Task<FeatureEditBatch> BuildValidatedEditBatchAsync(
        WfsPreparedEditRequest request,
        CancellationToken cancellationToken)
    {
        var editAdapterResult = await Edits.EditParameterAdapter.ConvertAsync(
            new Wfs20EditRequest
            {
                Operations = request.Operations,
                RollbackOnFailure = request.RollbackOnFailure
            },
            cancellationToken).ConfigureAwait(false);
        if (!editAdapterResult.IsSuccess || editAdapterResult.EditRequest == null)
        {
            throw InvalidEdit(editAdapterResult.ErrorMessage);
        }

        var optimizedEdit = Edits.EditProcessor.OptimizeEdit(editAdapterResult.EditRequest.Value, request.Resource);
        var editValidation = Edits.EditProcessor.ValidateEdit(optimizedEdit, request.Resource);
        if (!editValidation.IsValid)
        {
            throw InvalidEdit(editValidation.ErrorMessage);
        }

        return Edits.EditProcessor.ToFeatureEditBatch(optimizedEdit, request.Resource);
    }

    private static WfsTransactionException InvalidEdit(string? message)
        => new("InvalidParameterValue", message ?? "Invalid WFS transaction.", "Transaction");

    [RequiresPublishedLayerScope]
    private async Task<FeatureEditResult> WriteGatedEditBatchAsync(
        HttpContext context,
        (WfsPreparedEditRequest Request, ProtocolEditGate.PreparedGate Gate) input,
        CancellationToken cancellationToken)
    {
        var (request, gate) = input;
        var batchToWrite = gate.Rejections.Count == 0
            ? gate.Batch
            : FeatureEditGate.WithoutRejected(gate.Batch, gate.Rejections);
        var effectiveGeometryChangedFlags = FilterGeometryChangedFlags(
            gate.Batch,
            request.RequestGeometryChangedFlags,
            gate.Rejections);
        var perOperationGeometryChanged = BuildPerOperationGeometryChanged(
            batchToWrite.Operations,
            effectiveGeometryChangedFlags);
        var mutationEvents = request.EditStore is not null
            ? Edits.MutationEventService.ForWriter(request.EditStore.Writer)
            : Edits.MutationEventService;
        var outboxScopeData = await mutationEvents.ResolveOutboxScopeAsync(
            context,
            request.LayerId,
            HonuaTelemetry.Protocols.Wfs20,
            serviceId: request.ServiceName,
            serviceProtocol: MetadataV2ServiceProtocols.Wfs20,
            layerSrid: request.Resource.ReadSrid(),
            perOperationGeometryChanged: perOperationGeometryChanged,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        using var outboxScope = Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(outboxScopeData);
        var written = request.WriterTransaction is null
            ? await (request.EditStore?.Writer ?? Edits.FeatureWriter).ApplyEditsAsync(request.LayerId, batchToWrite, cancellationToken).ConfigureAwait(false)
            : await request.WriterTransaction.ApplyEditsAsync(request.LayerId, batchToWrite, cancellationToken).ConfigureAwait(false);
        return gate.Rejections.Count == 0
            ? written
            : FeatureEditGate.WithRejectedRows(written, gate.Batch, gate.Rejections);
    }

    private static async Task<FeatureEditResult> FinalizeMultiLayerTransactionAsync(
        IFeatureWriterTransaction writerTransaction,
        (FeatureEditResult AggregatedResult, List<(ProtocolEditGate.Target Target, FeatureEditBatch Batch, FeatureEditResult Result)> PendingAfterHooks) state,
        CancellationToken cancellationToken)
    {
        var (aggregatedResult, pendingAfterHooks) = state;
        if (!aggregatedResult.IsSuccess)
        {
            await writerTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return FeatureEditResult.Rollback(
                aggregatedResult.CreateResults,
                aggregatedResult.UpdateResults,
                aggregatedResult.DeleteResults);
        }

        var commitOutcome = await writerTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (commitOutcome == FeatureWriterTransactionCommitOutcome.Committed)
        {
            foreach (var (target, batch, result) in pendingAfterHooks)
            {
                await ProtocolEditGate.RunAfterAsync(target, batch, result).ConfigureAwait(false);
            }

            return aggregatedResult;
        }

        const string errorMessage = "Transaction commit outcome is unknown.";
        return FeatureEditResult.FailureWithUnknownCommitOutcome(
            MarkCommitOutcomeUnknown(aggregatedResult.CreateResults, errorMessage),
            MarkCommitOutcomeUnknown(aggregatedResult.UpdateResults, errorMessage),
            MarkCommitOutcomeUnknown(aggregatedResult.DeleteResults, errorMessage));
    }

    private static ImmutableArray<EditOperationResult> MarkCommitOutcomeUnknown(
        ImmutableArray<EditOperationResult> results,
        string errorMessage)
        => results
            .Select(result => EditOperationResult.FailureWithUnknownCommitOutcome(
                errorMessage,
                objectId: result.ObjectId))
            .ToImmutableArray();

    private static ImmutableArray<bool> FilterGeometryChangedFlags(
        FeatureEditBatch batch,
        ImmutableArray<bool> flags,
        IReadOnlyList<FeatureEditHookRejection> rejections)
    {
        if (rejections.Count == 0 || flags.IsDefaultOrEmpty)
        {
            return flags;
        }

        var rejectedKeys = rejections.Select(static rejection => (rejection.Kind, rejection.Index)).ToHashSet();
        var rows = FeatureEditRows.Enumerate(batch);
        var builder = ImmutableArray.CreateBuilder<bool>(Math.Max(0, flags.Length - rejections.Count));
        for (var i = 0; i < rows.Count && i < flags.Length; i++)
        {
            if (!rejectedKeys.Contains((rows[i].Kind, rows[i].Index)))
            {
                builder.Add(flags[i]);
            }
        }

        return builder.ToImmutable();
    }

    private IFeatureReader GateReader(WfsPreparedEditRequest request)
    {
        var reader = request.EditStore?.Reader ?? _featureReader;
        return request.Addressed is { } addressed
            ? new PublicationScopedFeatureReader(reader, addressed.ByRow)
            : reader;
    }

    private static AddressedPublications Addressing(ImmutableArray<PreparedTransactionOperation> operations)
    {
        var publications = operations
            .Select(static operation => operation.Descriptor.Publication)
            .DistinctBy(static publication => publication.Metadata.Id)
            .ToArray();
        var byRow = operations
            .Where(static operation => operation.EditOperation.Kind != FeatureEditOperationKind.Create)
            .Select(static operation => (
                Id: operation.EditOperation.ObjectId ?? operation.EditOperation.Feature!.Value.Id,
                operation.Descriptor.Publication))
            .DistinctBy(static addressed => (addressed.Id, addressed.Publication.Metadata.Id))
            .ToLookup(static addressed => addressed.Id, static addressed => addressed.Publication);
        return new(byRow, publications.Length == 1 ? publications[0] : null);
    }

    private static Dictionary<long, Feature>? BuildDeleteStoredRows(
        ImmutableArray<PreparedTransactionOperation> operations)
    {
        Dictionary<long, Feature>? stored = null;
        foreach (var operation in operations)
        {
            if (operation.ActionKind == TransactionActionKind.Delete &&
                operation.DeleteSnapshot is { } snapshot &&
                operation.EditOperation.ObjectId is { } objectId)
            {
                stored ??= new Dictionary<long, Feature>();
                stored[objectId] = snapshot;
            }
        }

        return stored;
    }
}
