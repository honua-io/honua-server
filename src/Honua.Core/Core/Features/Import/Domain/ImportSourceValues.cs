// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

// Import messages quote the values they are about, such as a date that could not be read or a repeated key.
// These versions keep the outcome, counts, codes, categories, row numbers and field names. They word every message
// without a value and leave out the link to the source file.
public static class ImportSourceValues
{
    public static ImportReport WithoutSourceValues(this ImportReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report with
        {
            Warnings = CountOf(report.Warnings),
            ErrorMessage = GenericFailure(report.ErrorMessage),
        };
    }

    public static ImportReportRowPage WithoutSourceValues(this ImportReportRowPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return page with { Rows = [.. page.Rows.Select(static row => row with { FeatureId = null, Reason = Describe(row.Category) })] };
    }

    public static ImportProgress WithoutSourceValues(this ImportProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return progress with
        {
            SourceUrl = null,
            Warnings = CountOf(progress.Warnings),
            ErrorMessage = GenericFailure(progress.ErrorMessage),
        };
    }

    public static string? GenericFailure(string? errorMessage)
        => string.IsNullOrWhiteSpace(errorMessage) ? null : BackgroundImportFailure.GenericMessage;

    public static string DescribeFailure(string? errorCode)
        => string.IsNullOrWhiteSpace(errorCode)
            ? BackgroundImportFailure.GenericMessage
            : $"Import failed ({errorCode}).";

    public static IReadOnlyList<string> CountOf(IReadOnlyList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        return warnings.Count switch
        {
            0 => [],
            1 => ["The import recorded 1 warning."],
            _ => [$"The import recorded {warnings.Count} warnings."],
        };
    }

    private static string Describe(string category) => category switch
    {
        ImportRowCategories.InvalidGeometry => "The geometry is not valid.",
        ImportRowCategories.RepairedGeometry => "The geometry was repaired.",
        ImportRowCategories.GeometryTooLarge => "The geometry is larger than the import limit.",
        ImportRowCategories.CoordinateOutOfRange => "A coordinate is outside the range of the coordinate reference system.",
        ImportRowCategories.TypeMismatch => "The value does not match the type of the column.",
        ImportRowCategories.MissingRequired => "A required value is missing.",
        ImportRowCategories.DuplicateKey => "The key value is used by another row.",
        ImportRowCategories.UnreadableRow => "The row could not be read.",
        ImportRowCategories.WriteFailed => "The row could not be written.",
        _ => "The row was rejected or changed by the import.",
    };
}
