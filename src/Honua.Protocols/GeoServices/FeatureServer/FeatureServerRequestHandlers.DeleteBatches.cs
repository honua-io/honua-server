// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string DeleteBatchRolledBackDescription =
        "Delete rolled back because another delete in the same request failed.";

    private const string DeleteCommitUnknownDescription =
        "The commit could not be confirmed; the features may have been deleted. Query the layer before retrying.";

    private static int DeleteBatchSize(EditLimits editLimits)
        => Math.Max(1, Math.Min(editLimits.MaxFeaturesPerEdit, editLimits.MaxEditsPerTransaction));

    // A where or geometry filter can select more features than one edit batch accepts. Those deletes run in
    // batches that share one writer transaction, so a failure in any batch leaves every feature in place.
    private static async Task<IResult> DeleteInSharedBatchesAsync(
        HttpContext context,
        DeleteFeaturesCall call,
        CancellationToken cancellationToken)
    {
        if (RefuseUnbatchableDelete(context, call) is { } refusal)
        {
            return refusal;
        }

        var editsHandler = ResolveEditsHandler(context);
        var (transaction, beginError) = await BeginDeleteTransactionAsync(context, editsHandler, call).ConfigureAwait(false);
        if (transaction is null)
        {
            return beginError!;
        }

        var batches = new DeleteBatches(editsHandler, call);
        return await RunInSharedEditTransactionAsync(
            new SharedEditTransactionWork
            {
                EditsHandler = editsHandler,
                Transaction = transaction,
                StageAsync = batches.StageAsync,
                CommitOutcomeUnknown = () => DeleteFailed(
                    FailEveryDelete(call.Request.Deletes!, DeleteCommitUnknownDescription, GeoServicesEditErrorCodes.CommitOutcomeUnknown)),
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static IResult? RefuseUnbatchableDelete(HttpContext context, DeleteFeaturesCall call)
    {
        if (!FeatureServerVersioning.IsDefaultVersion(call.Request.GdbVersion))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Too many features for one versioned deleteFeatures",
                [$"A delete on a named version is limited to {DeleteBatchSize(call.EditLimits)} features. Narrow the filter and retry."]);
        }

        if (!ApplyEditsIdempotency.TryResolveKey(context, out var idempotencyKey, out var idempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, idempotencyError!);
        }

        // A retry re-resolves the filter, so batch receipts could not tell it which rows the first attempt deleted.
        if (idempotencyKey is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Idempotency-Key is not supported for this deleteFeatures",
                [$"The filter matches more than {DeleteBatchSize(call.EditLimits)} features. Retry without Idempotency-Key, or delete by explicit objectIds."]);
        }

        return null;
    }

    private static async Task<(IFeatureWriterTransaction? Transaction, IResult? Error)> BeginDeleteTransactionAsync(
        HttpContext context,
        FeatureServerEditsHandler editsHandler,
        DeleteFeaturesCall call)
    {
        try
        {
            return (await editsHandler.BeginSharedEditTransactionAsync(GetTimeoutAwareCancellationToken(context)).ConfigureAwait(false), null);
        }
        catch (NotSupportedException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context,
                "Too many features for one deleteFeatures",
                [$"This data store cannot delete more than {DeleteBatchSize(call.EditLimits)} features in one transaction. Narrow the filter and retry."]));
        }
    }

    private static EditResult[] FailEveryDelete(object[] deletes, string description, int errorCode)
        => deletes
            .Select(delete => CreateLayerFailureResult(
                FeatureServerValueParser.TryConvertToLong(delete, out var objectId) ? objectId : null,
                description,
                errorCode))
            .ToArray();

    private static IResult DeleteSucceeded(EditResult[] deleteResults, long? editMoment)
        => DeleteResponse(new ApplyEditsResponse { AddResults = [], UpdateResults = [], DeleteResults = deleteResults, EditMoment = editMoment });

    private static IResult DeleteFailed(EditResult[] deleteResults)
        => DeleteResponse(new ApplyEditsResponse { AddResults = [], UpdateResults = [], DeleteResults = deleteResults, Success = false });

    private static IResult DeleteResponse(ApplyEditsResponse response)
        => Results.Json(response, FeatureServerJsonContext.Default.ApplyEditsResponse, contentType: "application/json");

    private sealed class DeleteFeaturesCall
    {
        public required string ServiceId { get; init; }

        public required int LayerId { get; init; }

        public required ApplyEditsRequest Request { get; init; }

        public required EditLimits EditLimits { get; init; }

        public bool IdsFromFilter { get; init; }

        public string? FilterFingerprint { get; init; }
    }

    private sealed class DeleteBatches(FeatureServerEditsHandler editsHandler, DeleteFeaturesCall call)
    {
        public async Task<SharedEditStage> StageAsync(AmbientFeatureEditTransaction ambient, CancellationToken cancellationToken)
        {
            var deletes = call.Request.Deletes!;
            var preconditions = call.Request.Preconditions;
            var batchSize = DeleteBatchSize(call.EditLimits);
            var results = new List<EditResult>(deletes.Length);
            long? editMoment = null;
            for (var offset = 0; offset < deletes.Length; offset += batchSize)
            {
                var end = Math.Min(offset + batchSize, deletes.Length);
                var batch = deletes[offset..end];
                var batchPreconditions = SlicePreconditions(preconditions, offset, end - offset);
                var batchResult = await editsHandler.HandleApplyEditsAsync(
                    call.ServiceId,
                    call.LayerId,
                    BatchRequest(batch, batchPreconditions),
                    call.EditLimits,
                    new ApplyEditsIdempotencyChoice(null),
                    ambient,
                    cancellationToken).ConfigureAwait(false);

                if (batchResult is not JsonHttpResult<ApplyEditsResponse> { Value: { } response })
                {
                    return SharedEditStage.ReturnWithoutCommit(batchResult);
                }

                if (!response.Success)
                {
                    return SharedEditStage.ReturnWithoutCommit(DeleteFailed(RolledBackResults(offset, response)));
                }

                results.AddRange(response.DeleteResults ?? []);
                editMoment = response.EditMoment ?? editMoment;
            }

            return SharedEditStage.CommitThenReturn(DeleteSucceeded([.. results], editMoment));
        }

        private static ImmutableArray<FeatureEditPrecondition> SlicePreconditions(
            ImmutableArray<FeatureEditPrecondition> preconditions,
            int offset,
            int length)
            => !preconditions.IsDefaultOrEmpty && offset + length <= preconditions.Length
                ? ImmutableArray.Create(preconditions.AsSpan(offset, length))
                : default;

        private ApplyEditsRequest BatchRequest(object[] batch, ImmutableArray<FeatureEditPrecondition> preconditions)
            => new()
            {
                Deletes = batch,
                Preconditions = preconditions,
                F = call.Request.F,
                RollbackOnFailure = call.Request.RollbackOnFailure,
                RollbackOnFailureExplicitlySet = call.Request.RollbackOnFailureExplicitlySet,
                UseGlobalIds = call.Request.UseGlobalIds,
                ReturnEditMoment = call.Request.ReturnEditMoment,
                GdbVersion = call.Request.GdbVersion,
            };

        // The failing batch keeps its own per-feature errors; every other delete, including any the failing
        // batch had staged, reports that it was rolled back.
        private EditResult[] RolledBackResults(int failedOffset, ApplyEditsResponse failedBatch)
        {
            var results = FailEveryDelete(call.Request.Deletes!, DeleteBatchRolledBackDescription, GeoServicesEditErrorCodes.OperationRolledBack);
            var failedResults = failedBatch.DeleteResults ?? [];
            for (var i = 0; i < failedResults.Length && failedOffset + i < results.Length; i++)
            {
                if (!failedResults[i].Success)
                {
                    results[failedOffset + i] = failedResults[i];
                }
            }

            return results;
        }
    }
}
