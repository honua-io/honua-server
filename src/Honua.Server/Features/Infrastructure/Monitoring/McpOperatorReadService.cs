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
using Honua.Core.Features.Shared.Models;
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

        var page = await RequireReportStore().ListImportsAsync(new ImportListQuery
        {
            Scope = new ImportReportScope
            {
                TenantId = CurrentTenantId,
                AllTenants = OperationTenantAuthorization.HasCrossTenantAccess(principal, services),
            },
            Statuses = [.. ParseJobStatuses(argument.Status).Select(static status => status.ToString())],
            After = ParseCursor(argument.Cursor),
            Limit = Math.Clamp(argument.Limit ?? DefaultLimit, 1, MaxLimit),
        }, cancellationToken).ConfigureAwait(false);

        var items = new List<McpImportSummaryDto>(page.Entries.Count);
        foreach (var entry in page.Entries)
        {
            if (await SummarizeAsync(principal, entry, cancellationToken).ConfigureAwait(false) is { } summary)
            {
                items.Add(summary);
            }
        }

        return JsonSerializer.SerializeToElement(new McpImportListDto
        {
            ImportCount = items.Count,
            NextCursor = page.Next?.Encode(),
            Imports = items,
        }, McpOperatorReadOutputJsonContext.Default.McpImportListDto);
    }

    // Null when the caller may not see the import, or when its job is already gone.
    private async Task<McpImportSummaryDto?> SummarizeAsync(ClaimsPrincipal principal, ImportListEntry entry, CancellationToken cancellationToken)
    {
        var job = services.GetService<IExecutionJobStore>() is { } jobStore
            ? await jobStore.GetAsync(entry.ImportId, cancellationToken).ConfigureAwait(false)
            : null;
        var visibleJob = job is not null && OperationTenantAuthorization.CanAccess(principal, services, OperationTenantAuthorization.OwnerTenantOf(job))
            ? ImportJobMessages.ForCaller(principal, services, job)
            : null;
        if (entry.Report is not { } report)
        {
            return visibleJob is null ? null : MapImportSummary(entry, visibleJob);
        }

        if (!OperationTenantAuthorization.CanAccess(principal, services, report.TenantId))
        {
            return null;
        }

        var visibleReport = AdminDataReadAuthority.CoversEveryLayer(principal, services) ? report : report.WithoutSourceValues();
        return MapImportSummary(entry with { Report = visibleReport }, visibleJob);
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

        var store = RequireReportStore();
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

    private IImportReportStore RequireReportStore()
        => services.GetService<IImportReportStore>()
            ?? throw new GeoprocessingStoreUnavailableException("Import reports require the system database.");

    private static McpImportSummaryDto MapImportSummary(ImportListEntry entry, ExecutionJobRecord? job) => new()
    {
        JobId = job?.OperationId,
        ReportId = entry.Report?.ReportId,
        Dataset = MapDataset(entry.Report),
        SourceName = entry.Report?.SourceName,
        Status = entry.Status,
        Outcome = OutcomeOf(entry),
        RowsStored = entry.Report?.RowsStored,
        RowsRejected = entry.Report?.RowsRejected,
        RowsRepaired = entry.Report?.RowsRepaired,
        Phase = job?.CurrentPhase,
        ErrorCode = entry.Report?.ErrorCode ?? job?.ErrorCode,
        ErrorMessage = entry.Report?.ErrorMessage ?? job?.ErrorMessage,
        CorrelationId = job?.Audit.CorrelationId,
        DefinitionId = job?.Spec.Parameters.GetValueOrDefault(ExecutionJobParameterKeys.DefinitionId),
        RequestedBy = entry.Report?.RunBy ?? job?.Audit.RequestedBy,
        CreatedAt = entry.StartedAt,
        UpdatedAt = job?.UpdatedAt ?? entry.Report?.FinishedAt ?? entry.StartedAt,
        CompletedAt = entry.Report?.FinishedAt ?? job?.CompletedAt,
    };

    // The status already settles what the report cannot know, so both fields tell the same.
    private static string? OutcomeOf(ImportListEntry entry) => entry.Report is null
        ? null
        : entry.Status switch
        {
            nameof(ExecutionJobStatus.Failed) => ImportReportOutcomes.Failed,
            nameof(ExecutionJobStatus.Cancelled) => ImportReportOutcomes.Cancelled,
            nameof(ExecutionJobStatus.Succeeded) when entry.Report.Outcome == ImportReportOutcomes.SucceededWithIssues
                => ImportReportOutcomes.SucceededWithIssues,
            nameof(ExecutionJobStatus.Succeeded) => ImportReportOutcomes.Succeeded,
            _ => ImportReportOutcomes.Running,
        };

    private static McpImportDatasetDto? MapDataset(ImportReport? report)
        => report is null ? null : new() { Schema = report.Dataset.Schema, Table = report.Dataset.Table };

    private static McpImportReportDto MapImportReport(ImportReport report, ImportReportRowPage rowPage) => new()
    {
        ReportId = report.ReportId,
        Dataset = MapDataset(report)!,
        SourceName = report.SourceName,
        SourceFormat = report.SourceFormat,
        Outcome = report.Outcome,
        ErrorCode = report.ErrorCode,
        ErrorMessage = report.ErrorMessage,
        RowsRead = report.RowsRead,
        RowsStored = report.RowsStored,
        RowsRejected = report.RowsRejected,
        RowsRepaired = report.RowsRepaired,
        Categories = report.Categories,
        Warnings = report.Warnings,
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

    private static TimeOrderedCursor? ParseCursor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return TimeOrderedCursor.Decode(value.Trim())
            ?? throw new GeoprocessingValidationException("cursor is not valid. Use nextCursor from an earlier answer.");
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
