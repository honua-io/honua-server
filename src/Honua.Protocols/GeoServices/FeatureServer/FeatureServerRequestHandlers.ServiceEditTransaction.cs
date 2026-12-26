// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    internal const int ServiceEditsIdempotencyLayerId = -1;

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
    private static async Task<ServiceEditTransactionOutcome> ApplyServiceEditsInSharedTransactionAsync(
        ServiceEditTransactionRequest request,
        CancellationToken cancellationToken)
    {
        if (await RejectVersionedServiceEditsAsync(request, cancellationToken).ConfigureAwait(false) is { } versionRejection)
        {
            return ServiceEditTransactionOutcome.FailedWithoutCommit(versionRejection);
        }

        var (transaction, beginError) = await BeginServiceEditTransactionAsync(request, cancellationToken).ConfigureAwait(false);
        if (transaction is null)
        {
            return ServiceEditTransactionOutcome.FailedWithoutCommit(beginError!);
        }

        var state = new SharedServiceEditTransactionState();
        var result = await RunInSharedEditTransactionAsync(
            new SharedEditTransactionWork
            {
                EditsHandler = request.EditsHandler,
                Transaction = transaction,
                StageAsync = async (ambient, ct) =>
                {
                    var stage = await StageServiceEditsForCommitAsync(request, ambient, ct).ConfigureAwait(false);
                    if (stage.Commit)
                    {
                        state.CommitAttempted = true;
                        state.CommittedResults = stage.CommittedResults;
                    }

                    return stage.Stage;
                },
                CommitOutcomeUnknown = () =>
                {
                    state.CommitUnknown = true;
                    state.CommittedResults = null;
                    return CreateServiceApplyEditsResult(BuildLayerFailureResults(
                        request.Layers,
                        ServiceEditsCommitUnknownDescription,
                        GeoServicesEditErrorCodes.CommitOutcomeUnknown));
                },
                Superseded = () =>
                {
                    state.CommittedResults = null;
                    return StandardErrorHelpers.CreateConflict(request.Context, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
                },
            },
            cancellationToken).ConfigureAwait(false);

        if (state.CommitUnknown)
        {
            return ServiceEditTransactionOutcome.CommitUnknown(result);
        }

        return state.CommitAttempted && state.CommittedResults is not null
            ? ServiceEditTransactionOutcome.Committed(result, state.CommittedResults)
            : ServiceEditTransactionOutcome.FailedWithoutCommit(result);
    }

    private sealed class SharedServiceEditTransactionState
    {
        public bool CommitAttempted { get; set; }

        public bool CommitUnknown { get; set; }

        public ServiceLayerEditResult[]? CommittedResults { get; set; }
    }

    private static async Task<(IFeatureWriterTransaction? Transaction, IResult? Error)> BeginServiceEditTransactionAsync(
        ServiceEditTransactionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await request.EditsHandler.BeginSharedEditTransactionAsync(cancellationToken).ConfigureAwait(false), null);
        }
        catch (NotSupportedException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                request.Context,
                "rollbackOnFailure=true is not supported for edits across layers on this data store",
                ["This data store cannot apply edits to several layers in one transaction. Set rollbackOnFailure=false or submit each layer separately."]));
        }
    }

    private static async Task<IResult?> RejectVersionedServiceEditsAsync(
        ServiceEditTransactionRequest request,
        CancellationToken cancellationToken)
    {
        var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
            request.Context, request.SharedOptions.GdbVersion, cancellationToken).ConfigureAwait(false);
        if (versionError is not null || versionContext is not { IsDefault: false })
        {
            return versionError;
        }

        return StandardErrorHelpers.CreateBadRequest(
            request.Context,
            "rollbackOnFailure=true is not supported for versioned edits across layers",
            ["Edits to a named version across several layers cannot be applied in one transaction. Set rollbackOnFailure=false or submit each layer separately."]);
    }

    private static async Task<(SharedEditStage Stage, bool Commit, ServiceLayerEditResult[]? CommittedResults)> StageServiceEditsForCommitAsync(
        ServiceEditTransactionRequest request,
        AmbientFeatureEditTransaction ambient,
        CancellationToken cancellationToken)
    {
        var staged = await StageServiceLayerEditsAsync(request, ambient, cancellationToken).ConfigureAwait(false);
        if (staged.Error is not null)
        {
            return (SharedEditStage.ReturnWithoutCommit(staged.Error), false, null);
        }

        if (staged.FailedLayerIndex is { } failedLayerIndex)
        {
            return (SharedEditStage.ReturnWithoutCommit(CreateServiceApplyEditsResult(
                BuildRolledBackServiceResults(request.Layers, staged.Results, failedLayerIndex))), false, null);
        }

        var answer = request.Claim is { } claim
            ? new AmbientEditAnswer(claim, DistributedApplyEditsIdempotencyStore.EncodeServiceEdits(claim.RequestFingerprint, staged.Results!))
            : null;
        return (SharedEditStage.CommitThenReturn(CreateServiceApplyEditsResult(staged.Results!), answer), true, staged.Results);
    }

    // Without a shared transaction each layer commits on its own, so each answers a retry of the request for itself.
    private static ApplyEditsIdempotencyChoice LayerKeyOf(ApplyEditsIdempotencyScope? request)
        => new(request?.IdempotencyKey, request?.RequestFingerprint) { WriteOutcome = new EditWriteOutcome() };

    // Caller keys cannot hold control characters, so this prefix keeps a service-level request's receipt out of reach of any standalone edit key.
    internal static string ServiceEditsIdempotencyKey(string callerKey)
        => "\u001fservice-edits\u001f" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callerKey))).ToLowerInvariant();

    private static async Task<StagedServiceEdits> StageServiceLayerEditsAsync(
        ServiceEditTransactionRequest request,
        AmbientFeatureEditTransaction ambient,
        CancellationToken cancellationToken)
    {
        var results = new ServiceLayerEditResult[request.Layers.Length];
        for (var i = 0; i < request.Layers.Length; i++)
        {
            var entry = request.Layers[i];
            // Service-level idempotency is reserved and recorded once in HandleServiceApplyEdits, so suppress per-layer idempotency reads.
            var layerResult = await request.EditsHandler.HandleApplyEditsAsync(
                request.ServiceId,
                entry.Id,
                CreateLayerApplyEditsRequest(entry, request.SharedOptions),
                request.EditLimits,
                new ApplyEditsIdempotencyChoice(null),
                ambient,
                cancellationToken).ConfigureAwait(false);

            if (layerResult is not JsonHttpResult<ApplyEditsResponse> { Value: { } response })
            {
                return new StagedServiceEdits { Error = layerResult };
            }

            results[i] = ToServiceLayerResult(request, entry.Id, response);

            if (!response.Success)
            {
                return new StagedServiceEdits { Results = results, FailedLayerIndex = i };
            }
        }

        return new StagedServiceEdits { Results = results };
    }

    private static ServiceLayerEditResult ToServiceLayerResult(
        ServiceEditTransactionRequest request,
        int layerId,
        ApplyEditsResponse response)
        => new()
        {
            Id = layerId,
            AddResults = response.AddResults ?? [],
            UpdateResults = response.UpdateResults ?? [],
            DeleteResults = response.DeleteResults ?? [],
            EditMoment = request.SharedOptions.ReturnEditMoment
                ? response.EditMoment ?? ResolveEditMoment(request.Context)
                : null
        };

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

        public EditReceiptClaim? Claim { get; init; }
    }

    private sealed class ServiceEditTransactionOutcome
    {
        public required IResult Result { get; init; }

        public bool MayHaveCommitted { get; private init; }

        public ServiceLayerEditResult[]? CommittedResults { get; private init; }

        public static ServiceEditTransactionOutcome Committed(IResult result, ServiceLayerEditResult[] committedResults)
            => new() { Result = result, MayHaveCommitted = true, CommittedResults = committedResults };

        public static ServiceEditTransactionOutcome CommitUnknown(IResult result)
            => new() { Result = result, MayHaveCommitted = true };

        public static ServiceEditTransactionOutcome FailedWithoutCommit(IResult result)
            => new() { Result = result };
    }

    private sealed class StagedServiceEdits
    {
        public IResult? Error { get; init; }

        public ServiceLayerEditResult[]? Results { get; init; }

        public int? FailedLayerIndex { get; init; }
    }
}
