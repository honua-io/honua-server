// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Models;

namespace Honua.Protocols.Ogc.Api.Features.Services;

internal static class OgcFeatureEditFailureMapper
{
    internal const string InvalidDataMessage = EditOperationFailureStatus.InvalidDataMessage;

    internal const string CommitOutcomeUnknownMessage =
        "The commit outcome is unknown; the write may have been applied. Query the resource before retrying.";

    internal static IResult ToResult(HttpContext context, EditOperationResult result, string serverDetail)
    {
        var status = DetermineStatus(result);
        if (result.IsCommitOutcomeUnknown && status != EditOperationFailureStatus.DatabaseUnavailableStatus)
        {
            return CreateUnknownCommitOutcome(context);
        }

        var clientDetail = string.IsNullOrWhiteSpace(result.ErrorMessage) ? serverDetail : result.ErrorMessage;
        return status switch
        {
            404 => StandardErrorHelpers.CreateNotFound(context, clientDetail),
            409 => StandardErrorHelpers.CreateConflict(context, clientDetail),
            403 => StandardErrorHelpers.CreateForbidden(context, clientDetail),
            400 => StandardErrorHelpers.CreateBadRequest(context, clientDetail),
            EditOperationFailureStatus.DatabaseUnavailableStatus => StandardErrorHelpers.CreateInterruptedWrite(context),
            _ => StandardErrorHelpers.CreateInternalServerError(context, serverDetail)
        };
    }

    internal static IResult CreateUnknownCommitOutcome(HttpContext context)
    {
        UnreachableDatabase.MarkWriteMayBeStored(context);
        return StandardErrorHelpers.CreateInternalServerError(context, CommitOutcomeUnknownMessage);
    }

    internal static int DetermineStatus(EditOperationResult editResult)
        => EditOperationFailureStatus.Of(editResult);
}
