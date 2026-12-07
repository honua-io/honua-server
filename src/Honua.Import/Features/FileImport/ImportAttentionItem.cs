// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;

namespace Honua.Import.FileImport;

internal sealed record ImportAttentionList
{
    public required IReadOnlyList<ImportAttentionItem> Items { get; init; }
}

// One needs-attention entry for the Console home work queue: an import that failed or left rejected or
// repaired rows, until someone acknowledges it or a later clean import to the same Dataset clears it.
internal sealed record ImportAttentionItem
{
    public required string ReportId { get; init; }

    public required ImportReportDataset Dataset { get; init; }

    public required string Outcome { get; init; }

    public required string Title { get; init; }

    public required string Summary { get; init; }

    public string? RunBy { get; init; }

    public bool RunByCaller { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public int RowsRejected { get; init; }

    public int RowsRepaired { get; init; }

    public required string ReportUrl { get; init; }

    public string? RejectedRowsUrl { get; init; }

    public required string AcknowledgeUrl { get; init; }

    public static ImportAttentionItem From(ImportReport report, string? caller) => new()
    {
        ReportId = report.ReportId,
        Dataset = report.Dataset,
        Outcome = report.Outcome,
        Title = report.Outcome == ImportReportOutcomes.Failed
            ? $"Import into {report.Dataset.Table} failed"
            : $"Import into {report.Dataset.Table} needs a look",
        Summary = Summarize(report),
        RunBy = report.RunBy,
        RunByCaller = caller is not null && string.Equals(caller, report.RunBy, StringComparison.Ordinal),
        FinishedAt = report.FinishedAt,
        RowsRejected = report.RowsRejected,
        RowsRepaired = report.RowsRepaired,
        ReportUrl = report.Url,
        RejectedRowsUrl = report.RejectedRowsUrl,
        AcknowledgeUrl = report.AcknowledgeUrl,
    };

    private static string Summarize(ImportReport report)
    {
        var counts = new List<string>(2);
        if (report.RowsRejected > 0)
        {
            counts.Add(Rows(report.RowsRejected, "rejected"));
        }

        if (report.RowsRepaired > 0)
        {
            counts.Add(Rows(report.RowsRepaired, "repaired"));
        }

        var rows = counts.Count == 0 ? null : string.Join(", ", counts);
        if (report.Outcome == ImportReportOutcomes.Failed)
        {
            return string.Join(". ", new[] { report.ErrorMessage ?? "The import failed.", rows }.OfType<string>());
        }

        var detail = string.Join(". ", new[] { rows, report.ErrorMessage }.OfType<string>());
        if (string.IsNullOrWhiteSpace(detail))
        {
            return $"{report.SourceName}: completed with issues.";
        }

        return detail.EndsWith('.') ? $"{report.SourceName}: {detail}" : $"{report.SourceName}: {detail}.";
    }

    private static string Rows(int count, string action)
        => string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "row" : "rows")} {action}");
}
