// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static (FeatureQuery Query, IResult? Error) ApplyCalculateWhereFilter(
        HttpContext context,
        MetadataV2Object resource,
        (string? WhereClause, FeatureQuery Query) input)
    {
        if (string.IsNullOrWhiteSpace(input.WhereClause) || input.WhereClause == "1=1")
        {
            return (input.Query, null);
        }

        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var parseResult = GeoServicesWhereClause.Parse(filterService, resource, input.WhereClause);
        if (!parseResult.IsSuccess)
        {
            return (input.Query, StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid where clause",
                [parseResult.ErrorMessage ?? "Invalid filter syntax."]));
        }

        if (parseResult.Expression is null)
        {
            return (input.Query, null);
        }

        // Reject predicates naming publisher-hidden fields so /calculate cannot act as a count/boolean oracle.
        var translationResult = filterService.Translate(parseResult.Expression, resource.WithoutHiddenSchemaFields());
        if (!translationResult.IsSuccess)
        {
            return (input.Query, StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid where clause",
                [translationResult.ErrorMessage ?? "Invalid filter syntax."]));
        }

        return (input.Query with { SqlFilter = translationResult.SqlFilter }, null);
    }

    // One calculate batch uses the pipeline transaction; further batches share a writer transaction so a later failure rolls back earlier batches, and a provider that cannot share a transaction refuses the split.
    private static async Task<CalculateOutcome> ApplyCalculateBatchesAsync(
        HttpContext httpContext,
        FeatureServerEditsHandler editsHandler,
        string serviceId,
        int layerId,
        CalculateUpdates updates,
        string? gdbVersion,
        EditLimits editLimits,
        int batchSize,
        bool versioned,
        CancellationToken cancellationToken)
    {
        if (updates.Length <= batchSize)
        {
            var single = await ApplyCalculateBatchLoopAsync(
                editsHandler,
                serviceId,
                layerId,
                updates,
                gdbVersion,
                editLimits,
                batchSize,
                ambient: null,
                cancellationToken).ConfigureAwait(false);
            if (single.Conflicted)
            {
                return CalculateOutcome.Conflict(single.Result!);
            }

            var committed = single.Succeeded
                ? new CalculateResponse { Success = true, UpdatedFeatureCount = single.UpdatedCount }
                : null;
            return CalculateOutcome.Final(single.Result!, single.MayHaveCommitted, committed);
        }

        if (versioned)
        {
            return CalculateOutcome.Final(StandardErrorHelpers.CreateBadRequest(
                httpContext,
                "Too many features for one versioned calculate",
                ["A versioned calculate that exceeds one edit batch cannot be applied atomically. Narrow the where clause and retry."]));
        }

        IFeatureWriterTransaction transaction;
        try
        {
            transaction = await editsHandler.BeginSharedEditTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return CalculateOutcome.Final(StandardErrorHelpers.CreateBadRequest(
                httpContext,
                "Too many features for one calculate",
                ["This provider cannot apply a calculate across multiple edit batches in one transaction. Narrow the where clause and retry."]));
        }

        var state = new SharedCalculateTransactionState();
        var result = await RunInSharedEditTransactionAsync(
            new SharedEditTransactionWork
            {
                EditsHandler = editsHandler,
                Transaction = transaction,
                StageAsync = async (ambient, ct) =>
                {
                    var batchResult = await ApplyCalculateBatchLoopAsync(
                        editsHandler,
                        serviceId,
                        layerId,
                        updates,
                        gdbVersion,
                        editLimits,
                        batchSize,
                        ambient,
                        ct).ConfigureAwait(false);
                    state.Conflicted = batchResult.Conflicted;
                    if (!batchResult.Succeeded)
                    {
                        return SharedEditStage.ReturnWithoutCommit(batchResult.Result!);
                    }

                    state.CommitAttempted = true;
                    state.CommittedResponse = new CalculateResponse { Success = true, UpdatedFeatureCount = batchResult.UpdatedCount };
                    return SharedEditStage.CommitThenReturn(
                        CalculateSucceeded(batchResult.UpdatedCount),
                        updates.Claim is { } claim
                            ? new AmbientEditAnswer(claim, DistributedApplyEditsIdempotencyStore.EncodeCalculate(claim.RequestFingerprint, state.CommittedResponse))
                            : null);
                },
                CommitOutcomeUnknown = () =>
                {
                    state.CommitUnknown = true;
                    state.CommittedResponse = null;
                    return CalculateUpdatedNothing();
                },
                Superseded = () =>
                {
                    state.CommittedResponse = null;
                    return StandardErrorHelpers.CreateConflict(httpContext, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
                },
            },
            cancellationToken).ConfigureAwait(false);
        if (state.Conflicted)
        {
            return CalculateOutcome.Conflict(result);
        }

        if (state.CommitUnknown)
        {
            return CalculateOutcome.Final(result, mayHaveCommitted: true);
        }

        return state.CommitAttempted && state.CommittedResponse is not null
            ? CalculateOutcome.Final(result, mayHaveCommitted: true, state.CommittedResponse)
            : CalculateOutcome.Final(result, mayHaveCommitted: false);
    }

    private sealed class SharedCalculateTransactionState
    {
        public bool Conflicted { get; set; }

        public bool CommitAttempted { get; set; }

        public bool CommitUnknown { get; set; }

        public CalculateResponse? CommittedResponse { get; set; }
    }

    private static async Task<(IResult? Result, int UpdatedCount, bool Succeeded, bool Conflicted, bool MayHaveCommitted)> ApplyCalculateBatchLoopAsync(
        FeatureServerEditsHandler editsHandler,
        string serviceId,
        int layerId,
        CalculateUpdates updates,
        string? gdbVersion,
        EditLimits editLimits,
        int batchSize,
        AmbientFeatureEditTransaction? ambient,
        CancellationToken cancellationToken)
    {
        var updatedCount = 0;
        for (var offset = 0; offset < updates.Length; offset += batchSize)
        {
            var batch = updates.Slice(offset..Math.Min(offset + batchSize, updates.Length));
            var applyRequest = new ApplyEditsRequest
            {
                Updates = batch.Features,
                RollbackOnFailure = true,
                GdbVersion = gdbVersion,
                Preconditions = batch.Preconditions is { } preconditions ? [.. preconditions] : default
            };
            // HandleCalculate holds the key for the whole operation. A shared transaction commits the answer itself.
            var receipt = ambient is null ? EditReceipt.ForCalculate(updates.Claim) : null;
            var batchResult = await editsHandler.HandleApplyEditsAsync(
                serviceId,
                layerId,
                applyRequest,
                editLimits,
                new ApplyEditsIdempotencyChoice(null) { WriteOutcome = new EditWriteOutcome { Receipt = receipt } },
                ambient,
                cancellationToken).ConfigureAwait(false);

            if (batchResult is not Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse> jsonResult ||
                jsonResult.Value is null)
            {
                var statusCode = ResolveLayerResultStatusCode(batchResult);
                var batchMayHaveCommitted = statusCode is not (>= 400 and < 500);
                // Nothing from this request stays committed when the batches share a transaction,
                // so the protocol error can be returned as-is. Independent batches still report a
                // partial calculate once an earlier batch has committed.
                if (ambient is not null || updatedCount == 0)
                {
                    return (batchResult, 0, false, false, ambient is null && batchMayHaveCommitted);
                }

                return (CalculateFailure(), updatedCount, false, false, true);
            }

            var batchResponse = jsonResult.Value;
            if (!batchResponse.Success)
            {
                var conflicted = batchResponse.UpdateResults?.Any(static r => IsCandidateChanged(r.Error?.Code)) == true;
                if (ambient is not null)
                {
                    return (CalculateFailure(), 0, false, conflicted, false);
                }

                var committedBeforeFailure = updatedCount;
                var batchCommitted = batchResponse.UpdateResults?.Count(static r => r.Success) ?? 0;
                var batchCommitUnknown = batchResponse.UpdateResults?.Any(
                    static r => r.Error?.Code == GeoServicesEditErrorCodes.CommitOutcomeUnknown) == true;
                updatedCount += batchCommitted;
                var mayHaveCommitted = updatedCount > 0 || batchCommitUnknown;
                return (CalculateFailure(updatedCount), updatedCount, false, conflicted && committedBeforeFailure == 0 && !mayHaveCommitted, mayHaveCommitted);
            }

            updatedCount += batchResponse.UpdateResults?.Count(static r => r.Success) ?? 0;
        }

        if (ambient is not null)
        {
            return (null, updatedCount, true, false, false);
        }

        return (Results.Json(
            new CalculateResponse { Success = true, UpdatedFeatureCount = updatedCount },
            FeatureServerJsonContext.Default.CalculateResponse,
            contentType: "application/json"), updatedCount, true, false, true);

        static IResult CalculateFailure(int updatedCount = 0)
            => Results.Json(
                new CalculateResponse { Success = false, UpdatedFeatureCount = updatedCount },
                FeatureServerJsonContext.Default.CalculateResponse,
                contentType: "application/json");
    }
}
