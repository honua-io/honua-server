// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Temporal;

// The problem mapping does not include provider internals.
internal static class TemporalProblemMapping
{
    public static bool TryMap(Exception ex, HttpContext context, out IResult problem)
    {
        var mapped = ex switch
        {
            TemporalValidationException validationEx => (StatusCodes.Status400BadRequest, validationEx.Message),
            TemporalLayerNotFoundException notFoundEx => (StatusCodes.Status404NotFound, notFoundEx.Message),
            ResourceAccessDeniedException => (StatusCodes.Status403Forbidden, "Access to this layer is denied."),
            TemporalNotSupportedException notSupportedEx => (StatusCodes.Status409Conflict, notSupportedEx.Message),
            TemporalRollbackNotPermittedException notPermittedEx => (StatusCodes.Status409Conflict, notPermittedEx.Message),
            _ => default((int StatusCode, string Detail)?),
        };
        if (mapped is not { } result)
        {
            problem = Results.Empty;
            return false;
        }

        problem = ProblemDetailsHelpers.CreateAdminProblem(
            context,
            result.StatusCode,
            ProblemDetailsHelpers.GetTitle(result.StatusCode),
            result.Detail);
        return true;
    }
}
