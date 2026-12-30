// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Infrastructure.Monitoring;

internal sealed class McpImportListDto
{
    public required int ImportCount { get; init; }

    public string? NextCursor { get; init; }

    public required IReadOnlyList<McpImportSummaryDto> Imports { get; init; }
}

internal sealed class McpImportSummaryDto
{
    // Null for an import that ran during its request.
    public string? JobId { get; init; }

    // Null for a job that has saved no report.
    public string? ReportId { get; init; }

    public McpImportDatasetDto? Dataset { get; init; }

    public string? SourceName { get; init; }

    public required string Status { get; init; }

    public string? Outcome { get; init; }

    public int? RowsStored { get; init; }

    public int? RowsRejected { get; init; }

    public int? RowsRepaired { get; init; }

    public string? Phase { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string? CorrelationId { get; init; }

    public string? DefinitionId { get; init; }

    public string? RequestedBy { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

internal sealed class McpImportDatasetDto
{
    public string? Schema { get; init; }

    public required string Table { get; init; }
}

internal sealed class McpImportReportDto
{
    public required string ReportId { get; init; }

    public required McpImportDatasetDto Dataset { get; init; }

    public required string SourceName { get; init; }

    public string? SourceFormat { get; init; }

    public required string Outcome { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public int? RowsRead { get; init; }

    public required int RowsStored { get; init; }

    public required int RowsRejected { get; init; }

    public required int RowsRepaired { get; init; }

    public required IReadOnlyDictionary<string, int> Categories { get; init; }

    public required IReadOnlyList<string> Warnings { get; init; }

    public required bool RowListTruncated { get; init; }

    public required bool RejectedRowsTruncated { get; init; }

    public required int Offset { get; init; }

    public required int Limit { get; init; }

    public required int TotalRows { get; init; }

    public int? NextOffset { get; init; }

    public required IReadOnlyList<McpImportReportRowDto> Rows { get; init; }
}

internal sealed class McpImportReportRowDto
{
    public required int Entry { get; init; }

    public int? SourceRow { get; init; }

    public string? FeatureId { get; init; }

    public required string Category { get; init; }

    public required string Action { get; init; }

    public required string Reason { get; init; }

    public string? Field { get; init; }
}

internal sealed class McpProposalListDto
{
    public required int ProposalCount { get; init; }

    public required bool Truncated { get; init; }

    public required IReadOnlyList<McpProposalSummaryDto> Proposals { get; init; }
}

internal sealed class McpProposalSummaryDto
{
    public required string ProposalId { get; init; }

    public required string Kind { get; init; }

    public required string Status { get; init; }

    public string? RequestedBy { get; init; }

    public string? RequestedByAgent { get; init; }

    public string? FindingId { get; init; }

    public required string Summary { get; init; }

    public string? ResolutionReason { get; init; }

    public required string RiskLevel { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(McpImportListDto))]
[JsonSerializable(typeof(McpImportReportDto))]
[JsonSerializable(typeof(McpProposalListDto))]
internal sealed partial class McpOperatorReadOutputJsonContext : JsonSerializerContext;
