// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const int CalculateMaxAttempts = 5;

    // Version edits have their own conflict model, so a versioned calculate carries no row state tokens.
    private enum CalculateRowGuard
    {
        StateToken,
        VersionManaged,
    }

    private sealed record CalculateExpressionPlan(
        List<(string Field, object? Value, bool HasValue, string? SqlExpression)> Expressions,
        string ObjectIdFieldName,
        CalculateRowGuard RowGuard);

    private sealed record CalculateUpdates(GeoServicesFeature[] Features, FeatureEditPrecondition[]? Preconditions)
    {
        public EditReceiptClaim? Claim { get; init; }

        public int Length => Features.Length;

        public CalculateUpdates Slice(Range range)
            => this with { Features = Features[range], Preconditions = Preconditions?[range] };
    }

    private readonly record struct CalculateExpressionError(string Field, string Message);

    private sealed class CalculateOutcome
    {
        public required IResult Result { get; init; }

        public bool Conflicted { get; private init; }

        public bool MayHaveCommitted { get; private init; }

        public CalculateResponse? CommittedResponse { get; private init; }

        public static CalculateOutcome Final(
            IResult result,
            bool mayHaveCommitted = false,
            CalculateResponse? committedResponse = null)
            => new()
            {
                Result = result,
                MayHaveCommitted = mayHaveCommitted,
                CommittedResponse = committedResponse
            };

        public static CalculateOutcome Conflict(IResult result) => new() { Result = result, Conflicted = true };
    }

    // The object id addresses the row to update, so a calculated one would send the other values to another row.
    private static bool IsFeatureIdentifier(MetadataV2Object resource, string field)
        => field.Equals(GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource), StringComparison.OrdinalIgnoreCase) ||
           field.Equals(resource.Editing?.GlobalIdField, StringComparison.OrdinalIgnoreCase);

    private static (CalculateUpdates? Updates, CalculateExpressionError? Error) BuildCalculateUpdates(
        ImmutableArray<Feature> candidates,
        CalculateExpressionPlan plan)
    {
        var updates = new GeoServicesFeature[candidates.Length];
        var preconditions = plan.RowGuard == CalculateRowGuard.StateToken
            ? new FeatureEditPrecondition[candidates.Length]
            : null;
        for (var i = 0; i < candidates.Length; i++)
        {
            var feature = candidates[i];
            var objectIdValue = feature.Attributes.TryGetValue(plan.ObjectIdFieldName, out var storedObjectId) && storedObjectId is not null
                ? storedObjectId
                : feature.Id;
            var (attributes, error) = EvaluateCalculateAttributes(feature, objectIdValue, plan);
            if (error is not null)
            {
                return (null, error);
            }

            updates[i] = new GeoServicesFeature { Attributes = attributes };
            if (preconditions is not null)
            {
                preconditions[i] = new FeatureEditPrecondition
                {
                    ObjectId = FeatureServerValueParser.TryConvertToLong(objectIdValue, out var publicObjectId) ? publicObjectId : feature.Id,
                    ExpectedStateToken = FeatureStateToken.FromReadSnapshot(feature)
                };
            }
        }

        return (new CalculateUpdates(updates, preconditions), null);
    }

    private static (Dictionary<string, object?> Attributes, CalculateExpressionError? Error) EvaluateCalculateAttributes(
        Feature feature,
        object objectIdValue,
        CalculateExpressionPlan plan)
    {
        var attributes = new Dictionary<string, object?>(plan.Expressions.Count + 1, StringComparer.OrdinalIgnoreCase)
        {
            [plan.ObjectIdFieldName] = objectIdValue
        };

        foreach (var (field, value, hasValue, sqlExpression) in plan.Expressions)
        {
            if (hasValue)
            {
                attributes[field] = value;
            }
            else if (TryEvaluateCalcExpression(sqlExpression!, feature.Attributes, out var calculatedValue, out var expressionError))
            {
                attributes[field] = calculatedValue;
            }
            else
            {
                return (attributes, new CalculateExpressionError(field, expressionError ?? "Expression is not supported."));
            }
        }

        return (attributes, null);
    }

    private static IResult CalculateSucceeded(int updatedCount)
        => Results.Json(
            new CalculateResponse { Success = true, UpdatedFeatureCount = updatedCount },
            FeatureServerJsonContext.Default.CalculateResponse,
            contentType: "application/json");

    private static IResult CalculateUpdatedNothing()
        => Results.Json(
            new CalculateResponse { Success = false, UpdatedFeatureCount = 0 },
            FeatureServerJsonContext.Default.CalculateResponse,
            contentType: "application/json");

    // Every calculate update targets a candidate it just read, so a missing row was deleted since that read.
    private static bool IsCandidateChanged(int? editErrorCode)
        => editErrorCode is GeoServicesEditErrorCodes.UpdateConflict or GeoServicesEditErrorCodes.NotFound;
}
