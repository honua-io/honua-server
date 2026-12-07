// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Import.Domain;

public static class ImportReportOutcomes
{
    public const string Running = "running";

    public const string Succeeded = "succeeded";

    public const string SucceededWithIssues = "succeeded-with-issues";

    public const string Failed = "failed";

    public const string Cancelled = "cancelled";
}

public static class ImportReportRoutes
{
    public const string Reports = "/api/v1/admin/import/reports";

    public static string Report(string reportId) => $"{Reports}/{Uri.EscapeDataString(reportId)}";
}

public sealed record ImportReportDataset
{
    public string? Schema { get; init; }

    public required string Table { get; init; }

    public string? PhysicalTable { get; init; }

    // The attribute that identifies each feature across imports, once the Dataset has one.
    public string? KeyField { get; init; }
}

// The saved account of one import into a Dataset: who ran it, what was read and stored, and which
// rows were rejected or repaired. Rows beyond the listing cap are counted, never listed.
public sealed record ImportReport
{
    public required string ReportId { get; init; }

    [JsonIgnore]
    public string? TenantId { get; init; }

    public required ImportReportDataset Dataset { get; init; }

    public string? RunBy { get; init; }

    public required string SourceName { get; init; }

    public required string SourceKind { get; init; }

    public string? SourceFormat { get; init; }

    public required string LoadMode { get; init; }

    public string Outcome { get; init; } = ImportReportOutcomes.Running;

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public int? RowsRead { get; init; }

    public int RowsStored { get; init; }

    public int RowsRejected { get; init; }

    public int RowsRepaired { get; init; }

    public IReadOnlyDictionary<string, int> Categories { get; init; } = new Dictionary<string, int>();

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public int RowsListed { get; init; }

    public bool RowListTruncated { get; init; }

    public bool RejectedRowsTruncated { get; init; }

    public DateTimeOffset? AcknowledgedAt { get; init; }

    public string? AcknowledgedBy { get; init; }

    public string Url => ImportReportRoutes.Report(ReportId);

    public string RowsUrl => $"{Url}/rows";

    public string? RejectedRowsUrl => RowsRejected > 0 ? $"{Url}/rejected-rows" : null;

    public string AcknowledgeUrl => $"{Url}/acknowledge";
}

public sealed record ImportReportRow
{
    public required int Entry { get; init; }

    public int? SourceRow { get; init; }

    public string? FeatureId { get; init; }

    public required string Category { get; init; }

    public required string Action { get; init; }

    public required string Reason { get; init; }

    public string? Field { get; init; }
}

public sealed record ImportReportRowPage
{
    public required IReadOnlyList<ImportReportRow> Rows { get; init; }

    public required int Offset { get; init; }

    public required int Limit { get; init; }

    public required int Total { get; init; }
}

public sealed record ImportRejectedRow
{
    public int? SourceRow { get; init; }

    public string? FeatureId { get; init; }

    public required string Reason { get; init; }

    public string? Field { get; init; }

    public string? SourcePropertiesJson { get; init; }

    public string? SourceGeometryWkt { get; init; }
}

// Who is asking: reports are visible within the caller's tenant, or everywhere to a cross-tenant administrator.
public sealed record ImportReportScope
{
    public string? TenantId { get; init; }

    public bool AllTenants { get; init; }

    public bool Includes(string? tenantId) => AllTenants || string.Equals(TenantId, tenantId, StringComparison.Ordinal);
}

public sealed record ImportReportDatasetQuery
{
    public required ImportReportScope Scope { get; init; }

    public required string Table { get; init; }

    public string? Schema { get; init; }

    public int Limit { get; init; } = 20;
}

public sealed record ImportReportRowQuery
{
    public required string ReportId { get; init; }

    public int Offset { get; init; }

    public int Limit { get; init; } = 100;

    public string? Action { get; init; }
}

public sealed record ImportReportRowBatch
{
    public required string ReportId { get; init; }

    public required int FirstEntry { get; init; }

    public required IReadOnlyList<ImportRowIssue> Rows { get; init; }
}

public sealed record ImportReportAcknowledgement
{
    public required string ReportId { get; init; }

    public string? AcknowledgedBy { get; init; }

    public required DateTimeOffset AcknowledgedAt { get; init; }
}
