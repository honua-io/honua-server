// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Validation.Contracts;
using Honua.Infrastructure.Models;

namespace Honua.Migration;

// A coverage batch reports each record's outcome with 200 while at least one coverage was imported. When every
// requested coverage failed, nothing was imported: a source service that was down or answered an error is 502
// (504 when every coverage timed out), so the operator retries the source; any data failure answers 422.
internal static class CoverageImportFailureProblem
{
    private const string FailedAction = "failed";
    private const string DataFailureCode = "import.coverage_failed";
    private const string SourceUnavailableCode = "import.coverage_source_unavailable";
    private const string SourceTimeoutCode = "import.coverage_source_timeout";
    private const string WarningCode = "import.coverage_warning";

    public static IResult? WhenNothingImported(HttpContext context, IReadOnlyList<OgcCoverageImportRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0 || records.Any(record => record.Action != FailedAction))
        {
            return null;
        }

        var (status, code) = Classify(records);
        var detail = string.Create(CultureInfo.InvariantCulture, $"None of the {records.Count} requested coverage(s) could be imported.");
        var problem = ProblemDetailsHelpers.CreateAdminProblemDetails(context, status, detail) with
        {
            Code = code,
            Errors = [.. records.SelectMany(ToFieldErrors)],
        };
        return ProblemDetailsHelpers.ToResult(problem);
    }

    private static (int Status, string Code) Classify(IReadOnlyList<OgcCoverageImportRecord> records)
    {
        if (!records.All(static record => OgcCoverageFailureKinds.IsSource(record.FailureKind)))
        {
            return (StatusCodes.Status422UnprocessableEntity, DataFailureCode);
        }

        return records.All(static record => record.FailureKind == OgcCoverageFailureKinds.SourceTimeout)
            ? (StatusCodes.Status504GatewayTimeout, SourceTimeoutCode)
            : (StatusCodes.Status502BadGateway, SourceUnavailableCode);
    }

    private static IEnumerable<FieldValidationError> ToFieldErrors(OgcCoverageImportRecord record, int index)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"/records/{index}");
        yield return FieldValidationError.Create(
            FailureCodeOf(record),
            record.ErrorMessage ?? "The coverage could not be imported.",
            path: path,
            fieldId: record.SourceCoverageId);
        for (var warning = 0; warning < record.Warnings.Length; warning++)
        {
            yield return FieldValidationError.Create(
                WarningCode,
                record.Warnings[warning],
                ValidationSeverity.Warning,
                string.Create(CultureInfo.InvariantCulture, $"{path}/warnings/{warning}"),
                record.SourceCoverageId);
        }
    }

    private static string FailureCodeOf(OgcCoverageImportRecord record) => record.FailureKind switch
    {
        OgcCoverageFailureKinds.SourceTimeout => SourceTimeoutCode,
        OgcCoverageFailureKinds.SourceUnavailable => SourceUnavailableCode,
        _ => DataFailureCode,
    };
}
