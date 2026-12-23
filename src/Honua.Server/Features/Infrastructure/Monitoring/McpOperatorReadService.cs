// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Monitoring;

internal sealed class McpOperatorReadService(
    IAuthorizationService authorization,
    IServiceProvider services) : IMcpOperatorReadService
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public async Task<JsonElement> ListImportsAsync(
        ClaimsPrincipal principal,
        McpListImportsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureAdminReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var jobStore = services.GetService<IExecutionJobStore>()
            ?? throw new GeoprocessingStoreUnavailableException("Durable job store is not configured.");
        var statuses = ParseJobStatuses(argument.Status);
        var limit = Math.Clamp(argument.Limit ?? DefaultLimit, 1, MaxLimit);
        var allTenants = OperationTenantAuthorization.HasCrossTenantAccess(principal, services);
        var tenantId = services.GetService<ITenantContext>()?.TenantId;

        var page = await jobStore.QueryAsync(new ExecutionJobQuery
        {
            Kind = ExecutionJobKind.FileImport,
            Statuses = statuses,
            ApplyTenantScope = !allTenants,
            TenantId = tenantId,
            IncludeUnassignedTenant = allTenants,
            Cursor = string.IsNullOrWhiteSpace(argument.Cursor) ? null : argument.Cursor.Trim(),
            Limit = limit,
        }, cancellationToken).ConfigureAwait(false);

        var items = page.Items
            .Where(job => OperationTenantAuthorization.CanAccess(principal, services, OperationTenantAuthorization.OwnerTenantOf(job)))
            .Select(MapImportSummary)
            .ToArray();

        return JsonSerializer.SerializeToElement(new McpImportListDto
        {
            ImportCount = items.Length,
            NextCursor = page.NextCursor,
            Imports = items,
        }, McpOperatorReadOutputJsonContext.Default.McpImportListDto);
    }

    public async Task<JsonElement> GetImportReportAsync(
        ClaimsPrincipal principal,
        McpGetImportReportArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureAdminReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var reportId = argument.ReportId?.Trim();
        if (string.IsNullOrWhiteSpace(reportId))
        {
            throw new GeoprocessingValidationException("reportId is required.");
        }

        var action = ParseRowAction(argument.Action);
        var offset = Math.Max(0, argument.Offset ?? 0);
        var limit = Math.Clamp(argument.Limit ?? DefaultLimit, 1, MaxLimit);

        var store = services.GetService<IImportReportStore>()
            ?? throw new GeoprocessingStoreUnavailableException("Import reports require the system database.");
        var report = await store.GetAsync(reportId, cancellationToken).ConfigureAwait(false);
        if (report is null || !OperationTenantAuthorization.CanAccess(principal, services, report.TenantId))
        {
            throw new GeoprocessingNotFoundException("Import report not found.");
        }

        var rowPage = await store.ListRowsAsync(new ImportReportRowQuery
        {
            ReportId = report.ReportId,
            Offset = offset,
            Limit = limit,
            Action = action,
        }, cancellationToken).ConfigureAwait(false);

        return JsonSerializer.SerializeToElement(
            MapImportReport(report, rowPage),
            McpOperatorReadOutputJsonContext.Default.McpImportReportDto);
    }

    public async Task<JsonElement> ListProposalsAsync(
        ClaimsPrincipal principal,
        McpListProposalsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureAdminReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var proposalStore = services.GetService<IOperationProposalStore>();
        if (!UnavailableOperationProposalStore.IsDurable(proposalStore))
        {
            throw new GeoprocessingStoreUnavailableException("Durable proposal store is not configured.");
        }

        var kindFilter = ParseOptionalKind(argument.Kind);
        var statusFilter = ParseOptionalStatus(argument.Status);
        var requestedBy = string.IsNullOrWhiteSpace(argument.RequestedBy) ? null : argument.RequestedBy.Trim();
        var tenantId = services.GetService<ITenantContext>()?.TenantId;

        var proposals = await proposalStore.ListActiveAsync(kindFilter, cancellationToken).ConfigureAwait(false);
        var items = proposals
            .Where(proposal =>
                OperationTenantAuthorization.CanAccess(principal, services, proposal.TenantId)
                && (proposal.Evidence is null || string.Equals(proposal.Evidence.TenantId, tenantId, StringComparison.Ordinal))
                && (statusFilter is null || proposal.Status == statusFilter.Value)
                && (requestedBy is null || string.Equals(proposal.RequestedBy, requestedBy, StringComparison.OrdinalIgnoreCase)))
            .Select(MapProposalSummary)
            .ToArray();

        return JsonSerializer.SerializeToElement(new McpProposalListDto
        {
            ProposalCount = items.Length,
            Proposals = items,
        }, McpOperatorReadOutputJsonContext.Default.McpProposalListDto);
    }

    private static McpImportSummaryDto MapImportSummary(ExecutionJobRecord job) => new()
    {
        JobId = job.OperationId,
        Status = job.Status.ToString(),
        Phase = job.CurrentPhase,
        ErrorMessage = job.ErrorMessage,
        DefinitionId = job.Spec.Parameters.GetValueOrDefault(ExecutionJobParameterKeys.DefinitionId),
        RequestedBy = job.Audit.RequestedBy,
        ReportId = job.OperationId,
        CreatedAt = job.CreatedAt,
        UpdatedAt = job.UpdatedAt,
        CompletedAt = job.CompletedAt,
    };

    private static McpImportReportDto MapImportReport(ImportReport report, ImportReportRowPage rowPage) => new()
    {
        ReportId = report.ReportId,
        SourceName = report.SourceName,
        SourceFormat = report.SourceFormat,
        Outcome = report.Outcome,
        ErrorCode = report.ErrorCode,
        ErrorMessage = report.ErrorMessage,
        RowsRead = report.RowsRead,
        RowsStored = report.RowsStored,
        RowsRejected = report.RowsRejected,
        RowsRepaired = report.RowsRepaired,
        RowListTruncated = report.RowListTruncated,
        RejectedRowsTruncated = report.RejectedRowsTruncated,
        Offset = rowPage.Offset,
        Limit = rowPage.Limit,
        TotalRows = rowPage.Total,
        NextOffset = rowPage.Offset + rowPage.Rows.Count < rowPage.Total ? rowPage.Offset + rowPage.Rows.Count : null,
        Rows = rowPage.Rows.Select(static row => new McpImportReportRowDto
        {
            Entry = row.Entry,
            SourceRow = row.SourceRow,
            FeatureId = row.FeatureId,
            Category = row.Category,
            Action = row.Action,
            Reason = row.Reason,
            Field = row.Field,
        }).ToArray(),
    };

    private static McpProposalSummaryDto MapProposalSummary(OperationProposal proposal) => new()
    {
        ProposalId = proposal.ProposalId,
        Kind = proposal.Kind.ToString(),
        Status = proposal.Status.ToString(),
        RequestedBy = proposal.RequestedBy,
        RequestedByAgent = proposal.RequestedByAgent,
        FindingId = proposal.AutonomyMetadata?.FindingId,
        Summary = proposal.Plan.Summary,
        RiskLevel = proposal.Plan.RiskLevel.ToString(),
        CreatedAt = proposal.CreatedAt,
        UpdatedAt = proposal.UpdatedAt,
    };

    private async Task EnsureAdminReadAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var resource = new DefaultHttpContext
        {
            User = principal,
            RequestAborted = cancellationToken
        };
        resource.Request.Method = HttpMethods.Get;

        var result = await authorization
            .AuthorizeAsync(principal, resource, AuthenticationExtensions.AdminPolicy)
            .ConfigureAwait(false);
        if (result is null || !result.Succeeded)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to read operator records.");
        }
    }

    private static ExecutionJobStatus[] ParseJobStatuses(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return [];
        }

        var parsed = new ExecutionJobStatus[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (!Enum.TryParse<ExecutionJobStatus>(values[i], ignoreCase: true, out var status)
                || !Enum.IsDefined(status))
            {
                throw new GeoprocessingValidationException($"Unsupported status '{values[i]}'.");
            }

            parsed[i] = status;
        }

        return parsed;
    }

    private static string? ParseRowAction(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is ImportRowActions.Rejected or ImportRowActions.Repaired
            ? normalized
            : throw new GeoprocessingValidationException($"Unsupported action '{value}'. Expected 'rejected' or 'repaired'.");
    }

    private static OperationClass? ParseOptionalKind(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Enum.TryParse<OperationClass>(value.Trim(), ignoreCase: true, out var kind) && Enum.IsDefined(kind)
            ? kind
            : throw new GeoprocessingValidationException($"Unsupported proposal kind '{value}'.");
    }

    private static OperationProposalStatus? ParseOptionalStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Enum.TryParse<OperationProposalStatus>(value.Trim(), ignoreCase: true, out var status) && Enum.IsDefined(status)
            ? status
            : throw new GeoprocessingValidationException($"Unsupported proposal status '{value}'.");
    }
}

internal sealed class McpImportListDto
{
    public required int ImportCount { get; init; }

    public string? NextCursor { get; init; }

    public required IReadOnlyList<McpImportSummaryDto> Imports { get; init; }
}

internal sealed class McpImportSummaryDto
{
    public required string JobId { get; init; }

    public required string Status { get; init; }

    public string? Phase { get; init; }

    public string? ErrorMessage { get; init; }

    public string? DefinitionId { get; init; }

    public string? RequestedBy { get; init; }

    public required string ReportId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

internal sealed class McpImportReportDto
{
    public required string ReportId { get; init; }

    public required string SourceName { get; init; }

    public string? SourceFormat { get; init; }

    public required string Outcome { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public int? RowsRead { get; init; }

    public required int RowsStored { get; init; }

    public required int RowsRejected { get; init; }

    public required int RowsRepaired { get; init; }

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

    public required string RiskLevel { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(McpImportListDto))]
[JsonSerializable(typeof(McpImportReportDto))]
[JsonSerializable(typeof(McpProposalListDto))]
internal sealed partial class McpOperatorReadOutputJsonContext : JsonSerializerContext;
