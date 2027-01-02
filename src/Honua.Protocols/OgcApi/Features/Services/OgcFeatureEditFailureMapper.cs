// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Exceptions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.ServiceDefaults;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal static class OgcFeatureEditFailureMapper
{
    internal const string InvalidDataMessage = EditOperationFailureStatus.InvalidDataMessage;

    internal const string CommitOutcomeUnknownMessage =
        "The commit outcome is unknown; the write may have been applied. Query the resource before retrying.";

    internal static IResult ToResult(HttpContext context, EditOperationResult result, string serverDetail)
    {
        if (result.IsCommitOutcomeUnknown)
        {
            return StandardErrorHelpers.CreateInternalServerError(context, CommitOutcomeUnknownMessage);
        }

        var status = DetermineStatus(result);
        var clientDetail = string.IsNullOrWhiteSpace(result.ErrorMessage) ? serverDetail : result.ErrorMessage;
        return status switch
        {
            404 => StandardErrorHelpers.CreateNotFound(context, clientDetail),
            409 => StandardErrorHelpers.CreateConflict(context, clientDetail),
            412 => Results.Problem(
                statusCode: StatusCodes.Status412PreconditionFailed,
                title: "Precondition Failed",
                detail: clientDetail),
            403 => StandardErrorHelpers.CreateForbidden(context, clientDetail),
            400 => StandardErrorHelpers.CreateBadRequest(context, clientDetail),
            _ => StandardErrorHelpers.CreateInternalServerError(context, serverDetail)
        };
    }

    internal static int DetermineStatus(EditOperationResult editResult)
        => EditOperationFailureStatus.Of(editResult);

    internal static bool HasClientFacingMapping(Exception exception)
        => exception is ValidationException or NotSupportedException
            || ExceptionMapper.IsLayerSourceRefusal(exception)
            || ExceptionMapper.IsRetryableServiceUnavailable(exception);

    internal static IResult MapKnownException(HttpContext context, Exception ex)
    {
        HonuaTelemetry.RecordException(Activity.Current, ex);
        return ex is ValidationException validationEx
            ? StandardErrorHelpers.CreateValidationError(context, validationEx)
            : StandardErrorHelpers.CreateFromException(context, ex);
    }

    internal static string? ResolveEffectiveIfNoneMatch(HttpContext context, string? ifNoneMatch)
        => string.IsNullOrWhiteSpace(ifNoneMatch)
            ? context.Request.Headers.IfNoneMatch.ToString()
            : ifNoneMatch;

    internal static IResult CreateConcurrentUpdateResult(
        (Feature? Current, string? IfMatch, string? IfNoneMatch) state,
        (IETagService ETagService, MetadataV2Object Resource) context)
    {
        var currentETag = state.Current.HasValue
            ? OgcFeatureEntityTag.Compute(state.Current.Value, context.ETagService, context.Resource)
            : null;
        if (!string.IsNullOrWhiteSpace(state.IfMatch) &&
            (currentETag is null || !OgcFeatureEntityTag.MatchesEntityOrRepresentation(state.IfMatch, currentETag, context.ETagService)))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status412PreconditionFailed,
                title: "Precondition Failed",
                detail: "The resource has been modified since the provided ETag.");
        }

        if (!string.IsNullOrWhiteSpace(state.IfNoneMatch) &&
            currentETag is not null &&
            OgcFeatureEntityTag.MatchesEntityOrRepresentation(state.IfNoneMatch, currentETag, context.ETagService, allowWeak: true))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status412PreconditionFailed,
                title: "Precondition Failed",
                detail: "The resource matches the If-None-Match precondition.");
        }

        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Conflict",
            detail: EditOperationResult.ConcurrentChangeMessage);
    }

    internal static async Task<FeatureEditBatch> BuildValidatedEditBatchAsync(
        (IEditParameterAdapter<OgcFeaturesEditRequest> Adapter, IEditProcessor Processor) pipeline,
        (OgcFeaturesEditRequest Request, MetadataV2Object Resource) input,
        CancellationToken cancellationToken)
    {
        var adapterResult = await pipeline.Adapter.ConvertAsync(input.Request, input.Resource, cancellationToken);
        if (!adapterResult.IsSuccess || adapterResult.EditRequest == null)
        {
            throw new ValidationException(adapterResult.ErrorMessage ?? "Invalid edit request.");
        }

        var optimizedEdit = pipeline.Processor.OptimizeEdit(adapterResult.EditRequest.Value, input.Resource);
        var validation = pipeline.Processor.ValidateEdit(optimizedEdit, input.Resource);
        if (!validation.IsValid)
        {
            throw new ValidationException(validation.ErrorMessage ?? "Invalid edit request.");
        }

        return pipeline.Processor.ToFeatureEditBatch(optimizedEdit, input.Resource);
    }
}
