// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class ObservabilityAuditEndpoints
{
    private const string JsonLinesContentType = "application/x-ndjson";
    private const string CefContentType = "text/plain; charset=utf-8";

    public static void MapObservabilityAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/observability/audit")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Observability", "Audit")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        group.MapGet("", HandleList)
            .WithDisplayName("List Audit Log Entries")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/export", HandleExport)
            .WithDisplayName("Export Audit Trail (SIEM)")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Stream the audit trail for SIEM ingestion as JSON Lines (default) or CEF, filtered by time range, actor, resource type, or action.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/verify", HandleVerify)
            .WithDisplayName("Verify Audit Trail Integrity")
            .WithSummary("Replay the tamper-evident hash chain and report whether the audit trail has been altered.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPost("/gap-attestations", HandleAttestGap)
            .WithDisplayName("Attest Audit Chain Downgrade Gap")
            .WithSummary("Append a keyed declaration for the unhashed rows a pre-hash-chain release wrote after a rollback. Existing rows are never rewritten.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
    }

    private static async Task<IResult> HandleList(
        HttpRequest request,
        [FromServices] IAuditLogReader reader,
        CancellationToken cancellationToken)
    {
        if (!TryParseAuditFilter(request.Query, out var filter, out var error))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest, ProblemDetailsHelpers.GetTitle(400), error);
        }

        AuditEventPage page;
        try
        {
            page = await reader.ListAsync(filter, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidAuditLogCursorException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest, ProblemDetailsHelpers.GetTitle(400), "cursor is malformed.");
        }
        var response = new ObservabilityAuditPageResponse
        {
            Items = page.Items.Select(MapRecord).ToArray(),
            NextCursor = page.NextCursor
        };

        return Results.Json(response, ObservabilityJsonContext.Default.ObservabilityAuditPageResponse);
    }

    internal static async Task<IResult> HandleExport(
        HttpContext context,
        [FromServices] IAuditLogExporter exporter,
        [FromServices] IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!TryParseExportFilter(context.Request.Query, out var filter, out var format, out var error))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest, ProblemDetailsHelpers.GetTitle(400), error);
        }

        var isCef = string.Equals(format, "cef", StringComparison.OrdinalIgnoreCase);
        context.Response.ContentType = isCef ? CefContentType : JsonLinesContentType;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var formatLabel = isCef ? "cef" : "jsonl";
        var summary = new AuditExportSummary { FormatLabel = formatLabel };
        var supportsTrailers = PrepareTruncationTrailer(context.Response);
        if (!supportsTrailers)
        {
            var truncated = await exporter.CheckTruncatedAsync(filter, cancellationToken).ConfigureAwait(false);
            if (truncated.HasValue)
            {
                context.Response.Headers[TruncatedTrailerHeader] = truncated.Value ? "true" : "false";
            }
        }
        try
        {
            await StreamExportLinesAsync(
                context.Response,
                exporter,
                new ExportStreamContext
                {
                    Filter = filter,
                    IsCef = isCef,
                    Summary = summary,
                    CancellationToken = cancellationToken,
                })
                .ConfigureAwait(false);
            if (supportsTrailers)
            {
                context.Response.AppendTrailer(TruncatedTrailerHeader, summary.Truncated ? "true" : "false");
            }

            summary.Completed = true;
        }
        finally
        {
            await RecordExportAuditAsync(auditLog, context, summary).ConfigureAwait(false);
        }

        return Results.Empty;
    }

    private const string TruncatedTrailerHeader = "X-Audit-Export-Truncated";

    private sealed class AuditExportSummary
    {
        public required string FormatLabel { get; init; }

        public long RowsExported { get; set; }

        public bool Completed { get; set; }

        public bool Truncated { get; set; }
    }

    private sealed class ExportStreamContext
    {
        public required AuditExportFilter Filter { get; init; }

        public bool IsCef { get; init; }

        public required AuditExportSummary Summary { get; init; }

        public CancellationToken CancellationToken { get; init; }
    }

    private static bool PrepareTruncationTrailer(HttpResponse response)
    {
        if (!response.SupportsTrailers())
        {
            return false;
        }

        response.DeclareTrailer(TruncatedTrailerHeader);
        return true;
    }

    private static async Task StreamExportLinesAsync(
        HttpResponse response,
        IAuditLogExporter exporter,
        ExportStreamContext streamContext)
    {
        var exportStatus = new AuditExportStatus();
        await using var writer = new StreamWriter(
            response.Body,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            await foreach (var record in exporter
                .ExportAsync(streamContext.Filter, exportStatus, streamContext.CancellationToken)
                .ConfigureAwait(false))
            {
                var line = streamContext.IsCef
                    ? AuditCefFormatter.Format(record)
                    : JsonSerializer.Serialize(MapRecord(record), ObservabilityJsonContext.Default.ObservabilityAuditRecordResponse);
                await writer.WriteLineAsync(line.AsMemory(), streamContext.CancellationToken).ConfigureAwait(false);
                streamContext.Summary.RowsExported++;
            }

            await writer.FlushAsync(streamContext.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            streamContext.Summary.Truncated = exportStatus.Truncated;
        }
    }

    private static Task<string?> RecordExportAuditAsync(
        IAuditLog auditLog,
        HttpContext context,
        AuditExportSummary summary)
    {
        var details = $"{{\"format\":\"{summary.FormatLabel}\",\"rowsExported\":{summary.RowsExported}," +
                      $"\"completed\":{(summary.Completed ? "true" : "false")}," +
                      $"\"truncated\":{(summary.Truncated ? "true" : "false")}}}";
        var actor = AuditContextResolver.ResolveActor(context, out var actorType);
        return auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.DataExport,
            Actor = actor,
            ActorType = actorType,
            ResourceType = "audit-log",
            ResourceId = summary.FormatLabel,
            Action = "audit.export",
            Outcome = summary.Completed ? AuditOutcome.Success : AuditOutcome.Failure,
            CorrelationId = context.TraceIdentifier,
            Details = details,
        }, CancellationToken.None);
    }

    private static async Task<IResult> HandleVerify(
        [FromServices] IAuditLogIntegrityVerifier verifier,
        CancellationToken cancellationToken)
    {
        var report = await verifier.VerifyAsync(cancellationToken).ConfigureAwait(false);
        return Results.Json(MapReport(report), ObservabilityJsonContext.Default.ObservabilityAuditIntegrityResponse);
    }

    private static async Task<IResult> HandleAttestGap(
        HttpContext context,
        ObservabilityAuditGapAttestationRequest? body,
        [FromServices] IAuditChainGapAttestor attestor,
        CancellationToken cancellationToken)
    {
        if (body?.GapFirstAuditId is not { } gapFirst || gapFirst <= 0 || string.IsNullOrWhiteSpace(body.Reason))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(400),
                "A request body with a positive 'gapFirstAuditId' and a non-empty 'reason' is required.");
        }

        var outcome = await attestor.AttestAsync(
            new AuditChainGapAttestationRequest
            {
                GapFirstAuditId = gapFirst,
                Reason = body.Reason,
                Actor = context.GetUserIdentity(),
                CorrelationId = context.TraceIdentifier,
                RemoteIp = context.Connection.RemoteIpAddress?.ToString(),
                UserAgent = context.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null,
            },
            cancellationToken).ConfigureAwait(false);

        return outcome.Status switch
        {
            AuditChainGapAttestationStatus.Attested when outcome is { Attestation: { } written, Report: { } report } =>
                Results.Json(
                    new ObservabilityAuditGapAttestationResponse
                    {
                        AttestationAuditId = written.AttestationAuditId,
                        AnchorAuditId = written.AnchorAuditId,
                        GapFirstAuditId = written.GapFirstAuditId,
                        GapLastAuditId = written.GapLastAuditId,
                        GapRowCount = written.GapRowCount,
                        ResumeAuditId = written.ResumeAuditId,
                        Verification = MapReport(report),
                    },
                    ObservabilityJsonContext.Default.ObservabilityAuditGapAttestationResponse,
                    statusCode: StatusCodes.Status201Created),
            AuditChainGapAttestationStatus.WriteFailed =>
                ProblemDetailsHelpers.CreateAdminProblem(
                    StatusCodes.Status503ServiceUnavailable, ProblemDetailsHelpers.GetTitle(503), outcome.Detail ?? "The attestation was not written."),
            _ => ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status409Conflict, ProblemDetailsHelpers.GetTitle(409), outcome.Detail ?? "The gap cannot be attested."),
        };
    }

    private static ObservabilityAuditIntegrityResponse MapReport(AuditIntegrityReport report)
        => new()
        {
            Verified = report.Verified,
            RowsChecked = report.RowsChecked,
            UnhashedRows = report.UnhashedRows,
            AttestedGapRows = report.AttestedGapRows,
            FirstBrokenAuditId = report.FirstBrokenAuditId,
            FailureReason = report.FailureReason,
            AnchorStatus = report.AnchorStatus.ToString(),
        };

    internal static bool TryParseExportFilter(
        IQueryCollection query,
        out AuditExportFilter filter,
        out string format,
        out string error)
    {
        filter = new AuditExportFilter();
        format = "jsonl";
        error = string.Empty;

        if (!QueryFilterParsers.TryParseDateTimeOffset(query, "from", out var from, out var parseError) ||
            !QueryFilterParsers.TryParseDateTimeOffset(query, "to", out var to, out parseError) ||
            !QueryFilterParsers.TryParseInt(query, "limit", out var limit, out parseError))
        {
            error = parseError;
            return false;
        }

        if (limit is <= 0 or > AuditExportLimits.MaxRows)
        {
            error = $"limit must be between 1 and {AuditExportLimits.MaxRows}.";
            return false;
        }

        var (hasAgent, hasAgentError) = QueryFilterParsers.ParseBool(query, "hasAgent");
        if (hasAgentError is not null)
        {
            error = hasAgentError;
            return false;
        }

        var requestedFormat = QueryFilterParsers.GetString(query, "format");
        if (!string.IsNullOrWhiteSpace(requestedFormat))
        {
            if (!string.Equals(requestedFormat, "jsonl", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(requestedFormat, "cef", StringComparison.OrdinalIgnoreCase))
            {
                error = "format must be 'jsonl' or 'cef'.";
                return false;
            }

            format = requestedFormat;
        }

        filter = filter with
        {
            From = from,
            To = to,
            Actor = QueryFilterParsers.GetString(query, "actor"),
            ActorAgent = QueryFilterParsers.GetString(query, "actorAgent"),
            HasAgent = hasAgent,
            ResourceType = QueryFilterParsers.GetString(query, "resourceType"),
            Action = QueryFilterParsers.GetString(query, "action"),
            Limit = limit,
        };

        return true;
    }

    internal static bool TryParseAuditFilter(IQueryCollection query, out AuditLogFilter filter, out string error)
    {
        filter = new AuditLogFilter();
        error = string.Empty;

        var (scalars, scalarError) = ParseAuditScalars(query);
        if (scalarError is not null)
        {
            error = scalarError;
            return false;
        }

        var (enums, enumError) = ParseAuditEnums(query);
        if (enumError is not null)
        {
            error = enumError;
            return false;
        }

        filter = filter with
        {
            From = scalars!.From,
            To = scalars.To,
            Actor = QueryFilterParsers.GetString(query, "actor"),
            ActorAgent = QueryFilterParsers.GetString(query, "actorAgent"),
            HasAgent = scalars.HasAgent,
            ActorTypes = enums!.ActorTypes,
            ResourceType = QueryFilterParsers.GetString(query, "resourceType"),
            ResourceId = QueryFilterParsers.GetString(query, "resourceId"),
            Action = QueryFilterParsers.GetString(query, "action"),
            EventTypes = enums.EventTypes,
            Outcomes = enums.Outcomes,
            CorrelationId = QueryFilterParsers.GetString(query, "correlationId"),
            PageSize = scalars.PageSize ?? 50,
            Cursor = QueryFilterParsers.GetString(query, "cursor")
        };

        return true;
    }

    private static (AuditScalarQuery? Value, string? Error) ParseAuditScalars(IQueryCollection query)
    {
        if (!QueryFilterParsers.TryParseDateTimeOffset(query, "from", out var from, out var error) ||
            !QueryFilterParsers.TryParseDateTimeOffset(query, "to", out var to, out error) ||
            !QueryFilterParsers.TryParseInt(query, "pageSize", out var pageSize, out error))
        {
            return (null, error);
        }

        var (hasAgent, hasAgentError) = QueryFilterParsers.ParseBool(query, "hasAgent");
        if (hasAgentError is not null)
        {
            return (null, hasAgentError);
        }

        return (new AuditScalarQuery
        {
            From = from,
            To = to,
            PageSize = pageSize,
            HasAgent = hasAgent,
        }, null);
    }

    private static (AuditEnumQuery? Value, string? Error) ParseAuditEnums(IQueryCollection query)
    {
        if (!QueryFilterParsers.TryParseEnumList<AuditActorType>(query, "actorType", out var actorTypes, out var error) ||
            !QueryFilterParsers.TryParseEnumList<AuditEventType>(query, "eventType", out var eventTypes, out error) ||
            !QueryFilterParsers.TryParseEnumList<AuditOutcome>(query, "outcome", out var outcomes, out error))
        {
            return (null, error);
        }

        return (new AuditEnumQuery
        {
            ActorTypes = actorTypes,
            EventTypes = eventTypes,
            Outcomes = outcomes,
        }, null);
    }

    private sealed record AuditScalarQuery
    {
        public DateTimeOffset? From { get; init; }
        public DateTimeOffset? To { get; init; }
        public int? PageSize { get; init; }
        public bool? HasAgent { get; init; }
    }

    private sealed record AuditEnumQuery
    {
        public IReadOnlyList<AuditActorType>? ActorTypes { get; init; }
        public IReadOnlyList<AuditEventType>? EventTypes { get; init; }
        public IReadOnlyList<AuditOutcome>? Outcomes { get; init; }
    }

    private static ObservabilityAuditRecordResponse MapRecord(AuditEventRecord record)
    {
        return new ObservabilityAuditRecordResponse
        {
            AuditId = record.AuditId,
            Timestamp = record.Timestamp,
            EventType = record.EventType.ToString(),
            Actor = record.Actor,
            ActorType = record.ActorType.ToString(),
            ActorAgent = record.ActorAgent,
            ResourceType = record.ResourceType,
            ResourceId = record.ResourceId,
            Action = record.Action,
            Outcome = record.Outcome.ToString(),
            CorrelationId = record.CorrelationId,
            RemoteIp = record.RemoteIp,
            UserAgent = record.UserAgent,
            Details = record.Details
        };
    }
}
