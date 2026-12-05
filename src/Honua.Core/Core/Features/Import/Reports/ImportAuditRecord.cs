// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.Import.Reports;

// How an import ended, in the words an administrator reviewing the audit log uses: which file went into which
// dataset, how many rows were stored and rejected, and who ran it.
public static class ImportAuditRecord
{
    public const string Started = "import.started";
    public const string Completed = "import.completed";
    public const string Failed = "import.failed";
    public const string Cancelled = "import.cancelled";

    public static string DatasetName(string? schema, string table)
        => string.IsNullOrWhiteSpace(schema) ? table : $"{schema}.{table}";

    public static AuditEvent Finished(ImportRequest request, ImportReport report) => new()
    {
        Timestamp = report.FinishedAt ?? TimeProvider.System.GetUtcNow(),
        EventType = AuditEventType.AdminAction,
        Actor = request.RequestedBy ?? AuditEvent.AnonymousActor,
        ActorType = request.RequestedBy is null ? AuditActorType.Anonymous : request.RequestedByType ?? AuditActorType.UserId,
        ResourceType = "dataset",
        ResourceId = DatasetName(report.Dataset.Schema, report.Dataset.Table),
        Action = ActionFor(report.Outcome),
        Outcome = report.Outcome is ImportReportOutcomes.Succeeded or ImportReportOutcomes.SucceededWithIssues
            ? AuditOutcome.Success
            : AuditOutcome.Failure,
        CorrelationId = string.IsNullOrWhiteSpace(request.CorrelationId) ? "-" : request.CorrelationId,
        Details = Details(request, report),
    };

    private static string ActionFor(string outcome) => outcome switch
    {
        ImportReportOutcomes.Succeeded or ImportReportOutcomes.SucceededWithIssues => Completed,
        ImportReportOutcomes.Cancelled => Cancelled,
        _ => Failed,
    };

    private static string Details(ImportRequest request, ImportReport report)
    {
        var details = new JsonObject
        {
            ["fileName"] = report.SourceName,
            ["dataset"] = DatasetName(report.Dataset.Schema, report.Dataset.Table),
            ["rowsStored"] = report.RowsStored,
            ["rowsRejected"] = report.RowsRejected,
            ["outcome"] = report.Outcome,
            ["reportId"] = report.ReportId,
        };
        AddIfPresent(details, AuditEvent.ActorNameDetail, request.RequestedByName);
        AddIfPresent(details, AuditEvent.ActorSubjectDetail, request.RequestedBySubject);
        AddIfPresent(details, "errorCode", report.ErrorCode);
        return details.ToJsonString();
    }

    private static void AddIfPresent(JsonObject details, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            details[key] = value;
        }
    }
}
