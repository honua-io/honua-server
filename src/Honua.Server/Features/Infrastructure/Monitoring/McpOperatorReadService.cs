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
using Honua.Server.Features.Admin.Jobs;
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
            .Select(job => MapImportSummary(ImportJobMessages.ForCaller(principal, services, job)))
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
            AdminDataReadAuthority.CoversEveryLayer(principal, services)
                ? MapImportReport(report, rowPage)
                : MapImportReport(report.WithoutSourceValues(), rowPage.WithoutSourceValues()),
            McpOperatorReadOutputJsonContext.Default.McpImportReportDto);
    }

    public async Task<JsonElement> ListProposalsAsync(
        ClaimsPrincipal principal,
        McpListProposalsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureAdminReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var filter = new ProposalFilter(ParseOptionalStatus(argument.Status), ParseOptionalKind(argument.Kind))
        {
            RequestedBy = string.IsNullOrWhiteSpace(argument.RequestedBy) ? null : argument.RequestedBy.Trim(),
        };
        var page = filter.Status is { } wanted && OperationProposalStatuses.HasEnded(wanted)
            ? await ReadEndedProposalsAsync(principal, filter, cancellationToken).ConfigureAwait(false)
            : await ReadActiveProposalsAsync(principal, filter, cancellationToken).ConfigureAwait(false);
        var items = page.Proposals.Select(MapProposalSummary).ToArray();

        return JsonSerializer.SerializeToElement(new McpProposalListDto
        {
            ProposalCount = items.Length,
            Truncated = page.Truncated,
            Proposals = items,
        }, McpOperatorReadOutputJsonContext.Default.McpProposalListDto);
    }

    private sealed record ProposalFilter(OperationProposalStatus? Status, OperationClass? Kind)
    {
        public string? RequestedBy { get; init; }
    }

    private sealed record ProposalPage(IEnumerable<OperationProposal> Proposals)
    {
        public bool Truncated { get; init; }
    }

    private async Task<ProposalPage> ReadActiveProposalsAsync(ClaimsPrincipal principal, ProposalFilter filter, CancellationToken cancellationToken)
    {
        var proposals = await RequireProposalStore().ListActiveAsync(filter.Kind, cancellationToken).ConfigureAwait(false);
        var visible = proposals.Where(proposal =>
            !OperationProposalStatuses.HasEnded(proposal.Status) && IsVisible(principal, filter, proposal));
        return new(await ListedProposalSettlement.KeepApprovableAsync(visible, services, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ProposalPage> ReadEndedProposalsAsync(ClaimsPrincipal principal, ProposalFilter filter, CancellationToken cancellationToken)
    {
        var query = new EndedProposalQuery(filter.Status!.Value, filter.Kind, MaxLimit + 1)
        {
            RequestedBy = filter.RequestedBy,
            Owner = OperationTenantAuthorization.IsMultiTenantAdmin(principal, services)
                ? null
                : new ProposalOwnerScope(CurrentTenantId) { IncludesUnowned = OperationTenantAuthorization.CanAccess(principal, services, ownerTenantId: null) },
        };
        var proposals = await RequireProposalStore().ListEndedAsync(query, cancellationToken).ConfigureAwait(false);
        return new(proposals.Take(MaxLimit).Where(proposal => IsVisible(principal, filter, proposal))) { Truncated = proposals.Count > MaxLimit };
    }

    private string? CurrentTenantId => services.GetService<ITenantContext>()?.TenantId;

    private bool IsVisible(ClaimsPrincipal principal, ProposalFilter filter, OperationProposal proposal)
        => OperationTenantAuthorization.CanAccess(principal, services, proposal.TenantId)
            && (proposal.Evidence is null || string.Equals(proposal.Evidence.TenantId, CurrentTenantId, StringComparison.Ordinal))
            && (filter.Status is null || proposal.Status == filter.Status.Value)
            && (filter.RequestedBy is null || string.Equals(proposal.RequestedBy, filter.RequestedBy, StringComparison.OrdinalIgnoreCase));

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
        ErrorCode = job.ErrorCode,
        ErrorMessage = job.ErrorMessage,
        CorrelationId = job.Audit.CorrelationId,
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
        Summary = ProposalContentView.SummaryOf(proposal),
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
