// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string ServiceEditsRolledBackDescription =
        "Operation rolled back because an edit in another layer failed.";

    private const string ServiceEditsCommitUnknownDescription =
        "The commit could not be confirmed; the edits may have been saved. Query the layers before retrying.";

    private static ApplyEditsRequest CreateLayerApplyEditsRequest(ServiceLayerEdits entry, ApplyEditsRequest sharedOptions)
        => new()
        {
            Adds = entry.Adds,
            Updates = entry.Updates,
            Deletes = entry.Deletes,
            F = sharedOptions.F,
            RollbackOnFailure = sharedOptions.RollbackOnFailure,
            RollbackOnFailureExplicitlySet = sharedOptions.RollbackOnFailureExplicitlySet,
            UseGlobalIds = sharedOptions.UseGlobalIds,
            ReturnEditMoment = sharedOptions.ReturnEditMoment,
            GdbVersion = sharedOptions.GdbVersion
        };

    // With rollbackOnFailure=true every layer writes through one writer transaction, so a failure in any layer leaves nothing committed in any layer.
    private static async Task<IResult> ApplyServiceEditsInSharedTransactionAsync(
        ServiceEditTransactionRequest request,
        CancellationToken cancellationToken)
    {
        var context = request.Context;
        if (!ApplyEditsIdempotency.TryResolveKey(context, out var idempotencyKey, out var idempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, idempotencyError!);
        }

        var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
            context, request.SharedOptions.GdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError is not null)
        {
            return versionError;
        }

        if (versionContext is { IsDefault: false })
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "rollbackOnFailure=true is not supported for versioned edits across layers",
                ["Edits to a named version across several layers cannot be applied in one transaction. Set rollbackOnFailure=false or submit each layer separately."]);
        }

        IFeatureWriterTransaction transaction;
        try
        {
            transaction = await request.EditsHandler.BeginSharedEditTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "rollbackOnFailure=true is not supported for edits across layers on this data store",
                ["This data store cannot apply edits to several layers in one transaction. Set rollbackOnFailure=false or submit each layer separately."]);
        }

        var ambient = new AmbientFeatureEditTransaction { Transaction = transaction };
        var committed = false;
        await using (transaction.ConfigureAwait(false))
        {
            try
            {
                var batchKey = new ApplyEditsIdempotencyChoice(
                    idempotencyKey is null ? null : DeriveScopedIdempotencyKey(idempotencyKey, ":service-edits"));
                var staged = await StageServiceLayerEditsAsync(request, new SharedServiceEdits(ambient, batchKey), cancellationToken)
                    .ConfigureAwait(false);
                if (staged.Error is not null)
                {
                    return staged.Error;
                }

                if (staged.FailedLayerIndex is { } failedLayerIndex)
                {
                    return CreateServiceApplyEditsResult(
                        BuildRolledBackServiceResults(request.Layers, staged.Results, failedLayerIndex));
                }

                committed = await request.EditsHandler.CommitAmbientEditTransactionAsync(ambient, cancellationToken)
                    .ConfigureAwait(false);
                if (!committed)
                {
                    // The rows may already be durable, so keep the idempotency reservations and do not roll back.
                    ambient.PreserveReservations = true;
                    return CreateServiceApplyEditsResult(BuildLayerFailureResults(
                        request.Layers,
                        ServiceEditsCommitUnknownDescription,
                        GeoServicesEditErrorCodes.CommitOutcomeUnknown));
                }

                return CreateServiceApplyEditsResult(staged.Results!);
            }
            finally
            {
                if (!committed && !ambient.PreserveReservations)
                {
                    await request.EditsHandler.RollbackAmbientEditTransactionAsync(ambient).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<StagedServiceEdits> StageServiceLayerEditsAsync(
        ServiceEditTransactionRequest request,
        SharedServiceEdits shared,
        CancellationToken cancellationToken)
    {
        var results = new ServiceLayerEditResult[request.Layers.Length];
        for (var i = 0; i < request.Layers.Length; i++)
        {
            var entry = request.Layers[i];
            var layerResult = await request.EditsHandler.HandleApplyEditsAsync(
                request.ServiceId,
                entry.Id,
                CreateLayerApplyEditsRequest(entry, request.SharedOptions),
                request.EditLimits,
                shared.IdempotencyKey,
                shared.Ambient,
                cancellationToken).ConfigureAwait(false);

            if (layerResult is not JsonHttpResult<ApplyEditsResponse> { Value: { } response })
            {
                return new StagedServiceEdits { Error = layerResult };
            }

            results[i] = new ServiceLayerEditResult
            {
                Id = entry.Id,
                AddResults = response.AddResults ?? [],
                UpdateResults = response.UpdateResults ?? [],
                DeleteResults = response.DeleteResults ?? [],
                EditMoment = request.SharedOptions.ReturnEditMoment
                    ? response.EditMoment ?? ResolveEditMoment(request.Context)
                    : null
            };

            if (!response.Success)
            {
                return new StagedServiceEdits { Results = results, FailedLayerIndex = i };
            }
        }

        return new StagedServiceEdits { Results = results };
    }

    // The failing layer keeps its own per-edit errors; every other layer reports its edits as rolled back.
    private static ServiceLayerEditResult[] BuildRolledBackServiceResults(
        ServiceLayerEdits[] layers,
        ServiceLayerEditResult[]? stagedResults,
        int failedLayerIndex)
    {
        var results = BuildLayerFailureResults(
            layers,
            ServiceEditsRolledBackDescription,
            GeoServicesEditErrorCodes.OperationRolledBack);
        var failedLayer = stagedResults![failedLayerIndex];
        failedLayer.EditMoment = null;
        results[failedLayerIndex] = failedLayer;
        return results;
    }

    private static ServiceLayerEditResult[] BuildLayerFailureResults(
        ServiceLayerEdits[] layers,
        string description,
        int errorCode)
        => layers
            .Select(layer => new ServiceLayerEditResult
            {
                Id = layer.Id,
                AddResults = (layer.Adds ?? [])
                    .Select(_ => CreateLayerFailureResult(objectId: null, description, errorCode))
                    .ToArray(),
                UpdateResults = (layer.Updates ?? [])
                    .Select(feature => CreateLayerFailureResult(TryGetSubmittedObjectId(feature), description, errorCode))
                    .ToArray(),
                DeleteResults = (layer.Deletes ?? [])
                    .Select(delete => CreateLayerFailureResult(
                        FeatureServerValueParser.TryConvertToLong(delete, out var objectId) ? objectId : null,
                        description,
                        errorCode))
                    .ToArray()
            })
            .ToArray();

    private sealed class ServiceEditTransactionRequest
    {
        public required HttpContext Context { get; init; }

        public required string ServiceId { get; init; }

        public required ServiceLayerEdits[] Layers { get; init; }

        public required ApplyEditsRequest SharedOptions { get; init; }

        public required EditLimits EditLimits { get; init; }

        public required FeatureServerEditsHandler EditsHandler { get; init; }
    }

    private sealed record SharedServiceEdits(AmbientFeatureEditTransaction Ambient, ApplyEditsIdempotencyChoice IdempotencyKey);

    private sealed class StagedServiceEdits
    {
        public IResult? Error { get; init; }

        public ServiceLayerEditResult[]? Results { get; init; }

        public int? FailedLayerIndex { get; init; }
    }
}
