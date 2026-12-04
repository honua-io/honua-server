// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Validation.Contracts;
using Honua.Infrastructure.Models;

namespace Honua.Import.RasterImport;

// The raster importer returns a failed result only for data it cannot import; store faults throw.
// The problem keeps the warnings gathered before the failure, such as a missing coordinate system.
internal static class RasterImportFailureProblem
{
    private const string WarningCode = "import.warning";

    public static IResult Create(HttpContext context, RasterImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var problem = ProblemDetailsHelpers.CreateAdminProblemDetails(
            context, StatusCodes.Status422UnprocessableEntity, result.ErrorMessage ?? "Raster import failed") with
        {
            Errors = result.Warnings.Count == 0
                ? null
                : [.. result.Warnings.Select(warning => FieldValidationError.Create(WarningCode, warning, ValidationSeverity.Warning))],
        };
        return ProblemDetailsHelpers.ToResult(problem);
    }
}
