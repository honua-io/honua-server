// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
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
using Honua.Server.Features.Operations;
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

        var proposalStore = RequireProposalStore();
        var kindFilter = ParseOptionalKind(argument.Kind);
        var statusFilter = ParseOptionalStatus(argument.Status);
        var requestedBy = string.IsNullOrWhiteSpace(argument.RequestedBy) ? null : argument.RequestedBy.Trim();
        var tenantId = services.GetService<ITenantContext>()?.TenantId;

        EndedProposalQuery? endedQuery = statusFilter is { } wanted && OperationProposalStatuses.HasEnded(wanted)
            ? new(wanted, kindFilter, MaxLimit)
            : null;
        var proposals = await (endedQuery is null
            ? proposalStore.ListActiveAsync(kindFilter, cancellationToken)
            : proposalStore.ListEndedAsync(endedQuery, cancellationToken)).ConfigureAwait(false);
        var visible = proposals
            .Where(proposal =>
                OperationTenantAuthorization.CanAccess(principal, services, proposal.TenantId)
                && (proposal.Evidence is null || string.Equals(proposal.Evidence.TenantId, tenantId, StringComparison.Ordinal))
                && (statusFilter is null || proposal.Status == statusFilter.Value)
                && (requestedBy is null || string.Equals(proposal.RequestedBy, requestedBy, StringComparison.OrdinalIgnoreCase)));
        var listed = endedQuery is null
            ? await ListedProposalSettlement.KeepApprovableAsync(visible, services, cancellationToken).ConfigureAwait(false)
            : visible;
        var items = listed.Select(MapProposalSummary).ToArray();

        return JsonSerializer.SerializeToElement(new McpProposalListDto
        {
            ProposalCount = items.Length,
            Truncated = endedQuery is not null && proposals.Count == MaxLimit,
            Proposals = items,
        }, McpOperatorReadOutputJsonContext.Default.McpProposalListDto);
    }

    private IOperationProposalStore RequireProposalStore()
    {
        var store = services.GetService<IOperationProposalStore>();
        return UnavailableOperationProposalStore.IsDurable(store)
            ? store
            : throw new GeoprocessingStoreUnavailableException("Durable proposal store is not configured.");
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
        ResolutionReason = proposal.ResolutionReason,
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
