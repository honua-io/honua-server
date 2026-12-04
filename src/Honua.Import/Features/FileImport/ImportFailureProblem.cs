// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Validation.Contracts;
using Honua.Infrastructure.Models;

namespace Honua.Import.FileImport;

// A synchronous import that did not complete answers with a problem, never with 200: 422 when the
// data cannot be imported as given, 409 when the target conflicts, 500 when the server failed.
internal static class ImportFailureProblem
{
    private const string FallbackDetail = "The import did not complete.";
    private const string WarningCode = "import.warning";

    public static IResult Create(HttpContext context, ImportResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var problem = ProblemDetailsHelpers.CreateAdminProblemDetails(
            context,
            StatusCodeFor(ImportFailureCodes.KindOf(result)),
            result.ErrorMessage ?? FallbackDetail) with
        {
            Code = result.ErrorCode,
            Errors = DetailsOf(result),
        };
        return ProblemDetailsHelpers.ToResult(problem);
    }

    internal static int StatusCodeFor(ImportFailureKind kind) => kind switch
    {
        ImportFailureKind.Conflict => StatusCodes.Status409Conflict,
        ImportFailureKind.ServerFault => StatusCodes.Status500InternalServerError,
        _ => StatusCodes.Status422UnprocessableEntity,
    };

    // Per-row issues first, then the import's warnings (for example, how many records were skipped).
    private static FieldValidationError[]? DetailsOf(ImportResult result)
    {
        FieldValidationError[] details =
        [
            .. result.ValidationErrors.Select(ToFieldError),
            .. result.Warnings.Select(warning => FieldValidationError.Create(WarningCode, warning, ValidationSeverity.Warning)),
        ];
        return details.Length == 0 ? null : details;
    }

    private static FieldValidationError ToFieldError(ImportValidationIssue issue)
        => FieldValidationError.Create(
            issue.Code,
            issue.Message,
            issue.Severity == ImportValidationSeverity.Warning ? ValidationSeverity.Warning : ValidationSeverity.Error,
            issue.FeatureIndex is { } index ? string.Create(CultureInfo.InvariantCulture, $"/features/{index}") : null,
            issue.Field);
}
