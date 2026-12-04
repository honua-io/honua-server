// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Validation.Contracts;
using Honua.Infrastructure.Models;

namespace Honua.Migration;

// A coverage batch reports each record's outcome with 200 while at least one coverage was imported.
// When every requested coverage failed, the status names the cause: 422 when any coverage's data could
// not be imported, 500 when this server failed, 504 when every source timed out, otherwise 502.
internal static class CoverageImportFailureProblem
{
    private const string FailedAction = "failed";
    private const string FailureCode = "import.coverage_failed";
    private const string WarningCode = "import.warning";

    public static IResult? WhenNothingImported(HttpContext context, IReadOnlyList<OgcCoverageImportRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0 || records.Any(record => record.Action != FailedAction))
        {
            return null;
        }

        var detail = string.Create(CultureInfo.InvariantCulture, $"None of the {records.Count} requested coverage(s) could be imported.");
        var problem = ProblemDetailsHelpers.CreateAdminProblemDetails(context, StatusCodeFor(records), detail) with
        {
            Code = FailureCode,
            Errors = [.. records.SelectMany((record, index) => DetailsOf(record, index))],
        };
        return ProblemDetailsHelpers.ToResult(problem);
    }

    internal static int StatusCodeFor(IReadOnlyList<OgcCoverageImportRecord> records)
    {
        var kinds = records.Select(record => record.FailureKind ?? CoverageImportFailureKinds.UnimportableData).ToHashSet(StringComparer.Ordinal);
        return kinds.Contains(CoverageImportFailureKinds.UnimportableData) ? StatusCodes.Status422UnprocessableEntity
            : kinds.Contains(CoverageImportFailureKinds.ServerFault) ? StatusCodes.Status500InternalServerError
            : kinds.All(kind => kind == CoverageImportFailureKinds.SourceTimedOut) ? StatusCodes.Status504GatewayTimeout
            : StatusCodes.Status502BadGateway;
    }

    private static IEnumerable<FieldValidationError> DetailsOf(OgcCoverageImportRecord record, int index)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"/records/{index}");
        yield return FieldValidationError.Create(
            FailureCode,
            record.ErrorMessage ?? "The coverage could not be imported.",
            path: path,
            fieldId: record.SourceCoverageId);
        foreach (var warning in record.Warnings)
        {
            yield return FieldValidationError.Create(WarningCode, warning, ValidationSeverity.Warning, path, record.SourceCoverageId);
        }
    }
}
