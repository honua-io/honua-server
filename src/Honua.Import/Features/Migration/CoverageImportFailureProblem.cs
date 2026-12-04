// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Validation.Contracts;
using Honua.Infrastructure.Models;

namespace Honua.Migration;

// A coverage batch reports each record's outcome with 200 while at least one coverage was imported.
// When every requested coverage failed, nothing was imported, so the request answers 422.
internal static class CoverageImportFailureProblem
{
    private const string FailedAction = "failed";
    private const string FailureCode = "import.coverage_failed";

    public static IResult? WhenNothingImported(HttpContext context, IReadOnlyList<OgcCoverageImportRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0 || records.Any(record => record.Action != FailedAction))
        {
            return null;
        }

        var detail = string.Create(CultureInfo.InvariantCulture, $"None of the {records.Count} requested coverage(s) could be imported.");
        var problem = ProblemDetailsHelpers.CreateAdminProblemDetails(context, StatusCodes.Status422UnprocessableEntity, detail) with
        {
            Code = FailureCode,
            Errors = [.. records.Select(ToFieldError)],
        };
        return ProblemDetailsHelpers.ToResult(problem);
    }

    private static FieldValidationError ToFieldError(OgcCoverageImportRecord record, int index)
        => FieldValidationError.Create(
            FailureCode,
            record.ErrorMessage ?? "The coverage could not be imported.",
            path: string.Create(CultureInfo.InvariantCulture, $"/records/{index}"),
            fieldId: record.SourceCoverageId);
}
