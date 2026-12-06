// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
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

        var editsHandler = ResolveEditsHandler(context);
        IFeatureWriterTransaction transaction;
        try
        {
            transaction = await editsHandler.BeginSharedEditTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Too many features for one deleteFeatures",
                [$"This data store cannot delete more than {DeleteBatchSize(call.EditLimits)} features in one transaction. Narrow the filter and retry."]);
        }

        var batches = new DeleteBatches(editsHandler, call, idempotencyKey);
        return await RunInSharedEditTransactionAsync(
            new SharedEditTransactionWork
            {
                EditsHandler = editsHandler,
                Transaction = transaction,
                StageAsync = batches.StageAsync,
                CommitOutcomeUnknown = () => DeleteResponse(
                    FailEveryDelete(call.Request.Deletes!, DeleteCommitUnknownDescription, GeoServicesEditErrorCodes.CommitOutcomeUnknown),
                    success: false),
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static EditResult[] FailEveryDelete(object[] deletes, string description, int errorCode)
        => deletes
            .Select(delete => CreateLayerFailureResult(
                FeatureServerValueParser.TryConvertToLong(delete, out var objectId) ? objectId : null,
                description,
                errorCode))
            .ToArray();

    private static IResult DeleteResponse(EditResult[] deleteResults, bool success, long? editMoment = null)
        => Results.Json(
            new ApplyEditsResponse { AddResults = [], UpdateResults = [], DeleteResults = deleteResults, Success = success, EditMoment = editMoment },
            FeatureServerJsonContext.Default.ApplyEditsResponse,
            contentType: "application/json");

    private sealed record DeleteFeaturesCall(string ServiceId, int LayerId, ApplyEditsRequest Request, EditLimits EditLimits);

    private sealed class DeleteBatches(FeatureServerEditsHandler editsHandler, DeleteFeaturesCall call, string? idempotencyKey)
    {
        public async Task<SharedEditStage> StageAsync(AmbientFeatureEditTransaction ambient, CancellationToken cancellationToken)
        {
            var deletes = call.Request.Deletes!;
            var batchSize = DeleteBatchSize(call.EditLimits);
            var results = new List<EditResult>(deletes.Length);
            long? editMoment = null;
            for (int offset = 0, batchIndex = 0; offset < deletes.Length; offset += batchSize, batchIndex++)
            {
                var batch = deletes[offset..Math.Min(offset + batchSize, deletes.Length)];
                var batchResult = await editsHandler.HandleApplyEditsAsync(
                    call.ServiceId,
                    call.LayerId,
                    BatchRequest(batch),
                    call.EditLimits,
                    new ApplyEditsIdempotencyChoice(idempotencyKey is null ? null : DeriveBatchIdempotencyKey(idempotencyKey, batchIndex)),
                    ambient,
                    cancellationToken).ConfigureAwait(false);

                if (batchResult is not JsonHttpResult<ApplyEditsResponse> { Value: { } response })
                {
                    return SharedEditStage.ReturnWithoutCommit(batchResult);
                }

                if (!response.Success)
                {
                    return SharedEditStage.ReturnWithoutCommit(DeleteResponse(RolledBackResults(offset, response), success: false));
                }

                results.AddRange(response.DeleteResults ?? []);
                editMoment = response.EditMoment ?? editMoment;
            }

            return SharedEditStage.CommitThenReturn(DeleteResponse([.. results], success: true, editMoment));
        }

        private ApplyEditsRequest BatchRequest(object[] batch)
            => new()
            {
                Deletes = batch,
                F = call.Request.F,
                RollbackOnFailure = call.Request.RollbackOnFailure,
                RollbackOnFailureExplicitlySet = call.Request.RollbackOnFailureExplicitlySet,
                UseGlobalIds = call.Request.UseGlobalIds,
                ReturnEditMoment = call.Request.ReturnEditMoment,
                GdbVersion = call.Request.GdbVersion,
            };

        // The failing batch keeps its own per-feature errors; every other delete reports that it was rolled back.
        private EditResult[] RolledBackResults(int failedOffset, ApplyEditsResponse failedBatch)
        {
            var results = FailEveryDelete(call.Request.Deletes!, DeleteBatchRolledBackDescription, GeoServicesEditErrorCodes.OperationRolledBack);
            var failedResults = failedBatch.DeleteResults ?? [];
            Array.Copy(failedResults, 0, results, failedOffset, Math.Min(failedResults.Length, results.Length - failedOffset));
            return results;
        }
    }
}
