// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const int FilteredDeleteMaxAttempts = 5;

    private static readonly FrozenSet<string> DeleteFeaturesAllowedBodyParameters =
        AllowedQueryParameters.DeleteFeatures
            .Concat(AllowedQueryParameters.ApplyEdits)
            .Append("deletes")
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private enum DeleteRowGuard
    {
        StateToken,
        VersionManaged,
    }

    private sealed class FilteredDeleteReservationState
    {
        public bool MayHaveCommitted { get; set; }
    }

    private sealed class FilteredDeleteRun
    {
        public required string ServiceId { get; init; }

        public required int LayerId { get; init; }

        public required ApplyEditsRequest Request { get; init; }

        public required PreparedFilteredDeleteQuery Prepared { get; init; }

        public required EditLimits EditLimits { get; init; }

        public EditReceipt? Receipt { get; init; }

        public required FilteredDeleteReservationState ReservationState { get; init; }
    }

    private sealed class FilteredDeleteRunOutcome
    {
        public required IResult Result { get; init; }

        public ApplyEditsResponse? CommittedResponse { get; init; }

        public static FilteredDeleteRunOutcome Final(IResult result, ApplyEditsResponse? committed = null)
            => new() { Result = result, CommittedResponse = committed };
    }

    private sealed class FilteredDeleteAttemptOutcome
    {
        public required IResult Result { get; init; }

        public bool Conflicted { get; init; }

        public bool MayHaveCommitted { get; init; }

        public ApplyEditsResponse? CommittedResponse { get; init; }

        public static FilteredDeleteAttemptOutcome Conflict(IResult result)
            => new() { Result = result, Conflicted = true };

        public static FilteredDeleteAttemptOutcome Committed(IResult result, ApplyEditsResponse response)
            => new() { Result = result, MayHaveCommitted = true, CommittedResponse = response };

        public static FilteredDeleteAttemptOutcome CommitUnknown(IResult result)
            => new() { Result = result, MayHaveCommitted = true };

        public static FilteredDeleteAttemptOutcome NotCommitted(IResult result)
            => new() { Result = result };
    }

    private static async Task<FilteredDeleteRunOutcome> RunFilteredDeleteWithRetriesAsync(
        HttpContext context,
        FilteredDeleteRun run,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var queryResult = await run.Prepared.FindMatchesAsync(cancellationToken).ConfigureAwait(false);
            if (TryFinishEmptyOrOverflowDelete(context, queryResult) is { } earlyOutcome)
            {
                return earlyOutcome;
            }

            var outcome = await RunFilteredDeleteAttemptAsync(
                context,
                new FilteredDeleteBatch(run, queryResult.Items),
                cancellationToken).ConfigureAwait(false);
            if (!outcome.Conflicted)
            {
                return FilteredDeleteRunOutcome.Final(outcome.Result, outcome.CommittedResponse);
            }

            if (attempt >= FilteredDeleteMaxAttempts)
            {
                var conflict = StandardErrorHelpers.CreateConflict(
                    context,
                    "Features matching the deleteFeatures filter kept changing during the delete. Retry the request.");
                return FilteredDeleteRunOutcome.Final(conflict);
            }
        }
    }

    private readonly record struct FilteredDeleteBatch(FilteredDeleteRun Run, ImmutableArray<Feature> Items);

    private static FilteredDeleteRunOutcome? TryFinishEmptyOrOverflowDelete(
        HttpContext context,
        QueryResult<Feature> queryResult)
    {
        if (queryResult.HasMoreResults)
        {
            var error = StandardErrorHelpers.CreateBadRequest(
                context,
                "deleteFeatures filter matched more features than the configured query limit.",
                ["Narrow the where or geometry filter, or delete by explicit objectIds."]);
            return FilteredDeleteRunOutcome.Final(error);
        }

        if (queryResult.Items.Length > 0)
        {
            return null;
        }

        var emptyResponse = new ApplyEditsResponse
        {
            AddResults = [],
            UpdateResults = [],
            DeleteResults = [],
            Success = true,
            EditMoment = ResolveEditMoment(context),
        };
        return FilteredDeleteRunOutcome.Final(DeleteResponse(emptyResponse), emptyResponse);
    }

    private static async Task<FilteredDeleteAttemptOutcome> RunFilteredDeleteAttemptAsync(
        HttpContext context,
        FilteredDeleteBatch batch,
        CancellationToken cancellationToken)
    {
        var run = batch.Run;
        var (ids, preconditions) = BuildFilteredDeleteTargets(batch.Items, run.Prepared);
        run.Request.Deletes = ids;
        run.Request.Preconditions = preconditions;
        ApplyStandaloneEditDefaults(run.Request);

        run.ReservationState.MayHaveCommitted = true;
        var result = await DispatchFilteredDeleteAsync(context, run, cancellationToken).ConfigureAwait(false);
        var outcome = ClassifyFilteredDeleteResult(result, run.Prepared.RowGuard);
        run.ReservationState.MayHaveCommitted = outcome.MayHaveCommitted;
        return outcome;
    }

    private static Task<IResult> DispatchFilteredDeleteAsync(
        HttpContext context,
        FilteredDeleteRun run,
        CancellationToken cancellationToken)
    {
        if (run.Request.Deletes!.Length > DeleteBatchSize(run.EditLimits))
        {
            var call = new DeleteFeaturesCall
            {
                ServiceId = run.ServiceId,
                LayerId = run.LayerId,
                Request = run.Request,
                EditLimits = run.EditLimits,
                IdsFromFilter = true,
            };
            return DeleteInSharedBatchesAsync(context, call, cancellationToken);
        }

        var editsHandler = ResolveEditsHandler(context);
        return editsHandler.HandleApplyEditsAsync(
            run.ServiceId,
            run.LayerId,
            run.Request,
            run.EditLimits,
            new ApplyEditsIdempotencyChoice(null) { WriteOutcome = new EditWriteOutcome { Receipt = run.Receipt } },
            cancellationToken: cancellationToken);
    }

    private static FilteredDeleteAttemptOutcome ClassifyFilteredDeleteResult(IResult result, DeleteRowGuard rowGuard)
    {
        if (result is JsonHttpResult<ApplyEditsResponse> { Value: { } response })
        {
            if (HasCommittedEditResult(response))
            {
                return FilteredDeleteAttemptOutcome.Committed(result, response);
            }

            if (HasCommitOutcomeUnknown(response))
            {
                return FilteredDeleteAttemptOutcome.CommitUnknown(result);
            }

            var conflicted = rowGuard == DeleteRowGuard.StateToken &&
                !response.Success &&
                response.DeleteResults?.Any(static r => IsCandidateChanged(r.Error?.Code)) == true;
            return conflicted
                ? FilteredDeleteAttemptOutcome.Conflict(result)
                : FilteredDeleteAttemptOutcome.NotCommitted(result);
        }

        return ResolveLayerResultStatusCode(result) is >= 400 and < 500
            ? FilteredDeleteAttemptOutcome.NotCommitted(result)
            : FilteredDeleteAttemptOutcome.CommitUnknown(result);
    }

    private static (object[] Ids, ImmutableArray<FeatureEditPrecondition> Preconditions) BuildFilteredDeleteTargets(
        ImmutableArray<Feature> items,
        PreparedFilteredDeleteQuery prepared)
    {
        var ids = new object[items.Length];
        var preconditions = prepared.RowGuard == DeleteRowGuard.StateToken
            ? ImmutableArray.CreateBuilder<FeatureEditPrecondition>(items.Length)
            : null;

        for (var i = 0; i < items.Length; i++)
        {
            var feature = items[i];
            var objectIdValue = GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, prepared.ObjectIdFieldName);
            ids[i] = objectIdValue;
            if (preconditions is not null)
            {
                preconditions.Add(new FeatureEditPrecondition
                {
                    ObjectId = FeatureServerValueParser.TryConvertToLong(objectIdValue, out var publicObjectId)
                        ? publicObjectId
                        : feature.Id,
                    ExpectedStateToken = FeatureStateToken.FromReadSnapshot(feature),
                });
            }
        }

        return (ids, preconditions is null ? default : preconditions.MoveToImmutable());
    }

    private static async Task<(ApplyEditsRequest? Request, IReadOnlyDictionary<string, StringValues>? BodyValues, string? Error, IResult? ErrorResult)> TryReadDeleteFeaturesFormAsync(
        HttpRequest request,
        ICommonQueryValidator queryValidator,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var values = form.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (!TryValidateAllowedParameters(values, queryValidator, DeleteFeaturesAllowedBodyParameters, out var bodyParameterError))
        {
            return (null, null, bodyParameterError ?? "Invalid request parameter.", null);
        }

        var parsed = TryParseDeleteFeaturesRequestFromValues(values);
        return (parsed.Request, ExtractDeleteFilterParameters(values), parsed.Error, null);
    }

    private static async Task<(ApplyEditsRequest? Request, IReadOnlyDictionary<string, StringValues>? BodyValues, string? Error, IResult? ErrorResult)> TryReadDeleteFeaturesJsonAsync(
        HttpRequest request,
        ICommonQueryValidator queryValidator,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null, "Invalid JSON payload.", null);
            }

            var jsonParameterError = ValidateDeleteFeaturesJsonParameters(document.RootElement, queryValidator);
            if (jsonParameterError is not null)
            {
                return (null, null, jsonParameterError, null);
            }

            var parsed = TryParseDeleteFeaturesRequestFromJson(document.RootElement);
            return (parsed.Request, ExtractDeleteFilterParametersFromJson(document.RootElement), parsed.Error, null);
        }
        catch (JsonException)
        {
            return (null, null, "Invalid JSON payload.", null);
        }
    }

    private static string? ValidateDeleteFeaturesJsonParameters(JsonElement root, ICommonQueryValidator queryValidator)
    {
        var keys = root.EnumerateObject()
            .Select(static property => property.Name)
            .Where(static name => !name.Equals("callback", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var repeated = keys.GroupBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(static group => group.Skip(1).Any());
        if (repeated is not null)
        {
            return $"Parameter '{repeated.Key}' is given more than once.";
        }

        return QueryParameterValidationHelpers.GetValidationError(
            queryValidator,
            keys,
            DeleteFeaturesAllowedBodyParameters);
    }

    private static IResult CreateDeleteUnsupportedMediaTypeResult(HttpRequest request, string? receivedContentType)
        => ValidationErrorHelpers.CreateUnsupportedMediaType(
            request.HttpContext,
            receivedContentType ?? "(missing)",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "application/json",
                "application/*+json",
                "application/x-www-form-urlencoded",
                "multipart/form-data",
            });
}
