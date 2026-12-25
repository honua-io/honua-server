// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;

namespace Honua.Import.FileImport;

// Saved import reports for the person who owns the data: read like the Dataset's admin detail, within the
// caller's tenant. Data problems are reported here, on the Dataset, not through operations alerts.
internal static class ImportReportEndpoints
{
    private const int DefaultRowPageSize = 100;
    private const int MaxRowPageSize = 1_000;
    private const string ReportNotFound = "Import report not found";

    public static void MapImportReportRoutes(IEndpointRouteBuilder group)
    {
        _ = group.MapGet("/reports", HandleListReports)
            .RequireAdminAuthorization()
            .WithName("ListImportReportsV1")
            .WithSummary("List the saved import reports for a Dataset");
        _ = group.MapGet("/reports/{reportId}", HandleGetReport)
            .RequireAdminAuthorization()
            .WithName("GetImportReportV1")
            .WithSummary("Get a saved import report");
        _ = group.MapGet("/reports/{reportId}/rows", HandleListRows)
            .RequireAdminAuthorization()
            .WithName("ListImportReportRowsV1")
            .WithSummary("Page through the rows an import rejected or repaired");
        _ = group.MapGet("/reports/{reportId}/rejected-rows", ImportRejectedRowsDownload.HandleAsync)
            .RequireAdminAuthorization()
            .WithName("DownloadImportRejectedRowsV1")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Download the rejected source rows with the reason for each");
        _ = group.MapPost("/reports/{reportId}/acknowledge", HandleAcknowledge)
            .RequireAdminAuthorization()
            .WithName("AcknowledgeImportReportV1")
            .WithSummary("Acknowledge an import report so it leaves the needs-attention list");
        _ = group.MapGet("/attention", HandleListAttention)
            .RequireAdminAuthorization()
            .WithName("ListImportsNeedingAttentionV1")
            .WithSummary("List imports with rejected or repaired rows, or that failed, that nobody has acknowledged");
    }

    internal static ImportReportScope ScopeOf(HttpContext context) => new()
    {
        TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
        AllTenants = OperationTenantAuthorization.HasCrossTenantAccess(context),
    };

    // The report store needs the system database; without one there are no reports to read.
    internal static async Task<IImportReportStore?> RequireStoreAsync(HttpContext context)
    {
        var store = context.RequestServices.GetService<IImportReportStore>();
        if (store is null)
        {
            await AdminResponseWriter.WriteErrorAsync(
                context, "Import reports need the system database.", StatusCodes.Status503ServiceUnavailable);
        }

        return store;
    }

    // A report in another tenant answers exactly like a missing one.
    internal static async Task<ImportReport?> FindVisibleReportAsync(HttpContext context, IImportReportStore store)
    {
        var reportId = context.GetRouteValue("reportId")?.ToString() ?? string.Empty;
        var report = await store.GetAsync(reportId, context.RequestAborted).ConfigureAwait(false);
        if (report is null || !OperationTenantAuthorization.CanAccess(context, report.TenantId))
        {
            await AdminResponseWriter.WriteErrorAsync(context, ReportNotFound, StatusCodes.Status404NotFound);
            return null;
        }

        return report;
    }

    // The import job status links to the job's report once the import has started writing it.
    internal static async Task<ImportProgress> LinkReportAsync(HttpContext context, ImportProgress progress)
    {
        if (context.RequestServices.GetService<IImportReportStore>() is not { } store)
        {
            return progress;
        }

        try
        {
            var report = await store.GetAsync(progress.JobId, context.RequestAborted).ConfigureAwait(false);
            return report is null ? progress : progress with { ReportUrl = report.Url };
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            return progress;
        }
    }

    private static async Task HandleListReports(HttpContext context)
    {
        if (await RequireStoreAsync(context).ConfigureAwait(false) is not { } store)
        {
            return;
        }

        var table = context.Request.Query["table"].ToString();
        if (string.IsNullOrWhiteSpace(table))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "The table query parameter names the Dataset.", StatusCodes.Status400BadRequest);
            return;
        }

        var schema = context.Request.Query["schema"].ToString();
        var reports = await store.ListForDatasetAsync(new ImportReportDatasetQuery
        {
            Scope = ScopeOf(context),
            Table = table,
            Schema = string.IsNullOrWhiteSpace(schema) ? null : schema,
        }, context.RequestAborted).ConfigureAwait(false);
        await Results.Json(new ImportReportList { Reports = Visible(context, reports) }, ImportJsonContext.Default.ImportReportList)
            .ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task HandleGetReport(HttpContext context)
    {
        if (await RequireStoreAsync(context).ConfigureAwait(false) is { } store
            && await FindVisibleReportAsync(context, store).ConfigureAwait(false) is { } report)
        {
            await Results.Json(ForCaller(context, report), ImportJsonContext.Default.ImportReport).ExecuteAsync(context).ConfigureAwait(false);
        }
    }

    private static async Task HandleListRows(HttpContext context)
    {
        if (await RequireStoreAsync(context).ConfigureAwait(false) is not { } store
            || await FindVisibleReportAsync(context, store).ConfigureAwait(false) is not { } report)
        {
            return;
        }

        var action = context.Request.Query["action"].ToString();
        if (action.Length > 0 && action is not (ImportRowActions.Rejected or ImportRowActions.Repaired))
        {
            await AdminResponseWriter.WriteErrorAsync(context, "action must be 'rejected' or 'repaired'.", StatusCodes.Status400BadRequest);
            return;
        }

        var page = await store.ListRowsAsync(new ImportReportRowQuery
        {
            ReportId = report.ReportId,
            Offset = QueryInt(context, "offset") ?? 0,
            Limit = Math.Clamp(QueryInt(context, "limit") ?? DefaultRowPageSize, 1, MaxRowPageSize),
            Action = action.Length == 0 ? null : action,
        }, context.RequestAborted).ConfigureAwait(false);
        var visible = AdminDataReadAuthority.CoversEveryLayer(context) ? page : page.WithoutSourceValues();
        await Results.Json(visible, ImportJsonContext.Default.ImportReportRowPage).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task HandleAcknowledge(HttpContext context)
    {
        if (!await ImportEndpoints.AuthorizeImportMutationAsync(context, context.RequestAborted).ConfigureAwait(false)
            || await RequireStoreAsync(context).ConfigureAwait(false) is not { } store
            || await FindVisibleReportAsync(context, store).ConfigureAwait(false) is not { } report)
        {
            return;
        }

        _ = await store.AcknowledgeAsync(new ImportReportAcknowledgement
        {
            ReportId = report.ReportId,
            AcknowledgedBy = CanonicalSecurityActor.Resolve(context.User)?.ActorId,
            AcknowledgedAt = DateTimeOffset.UtcNow,
        }, context.RequestAborted).ConfigureAwait(false);
        await Results.NoContent().ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task HandleListAttention(HttpContext context)
    {
        if (await RequireStoreAsync(context).ConfigureAwait(false) is not { } store)
        {
            return;
        }

        var caller = CanonicalSecurityActor.Resolve(context.User)?.ActorId;
        var reports = await store.ListNeedingAttentionAsync(ScopeOf(context), context.RequestAborted).ConfigureAwait(false);
        var items = Visible(context, reports).Select(report => ImportAttentionItem.From(report, caller)).ToArray();
        await Results.Json(new ImportAttentionList { Items = items }, ImportJsonContext.Default.ImportAttentionList)
            .ExecuteAsync(context).ConfigureAwait(false);
    }

    // Lists apply the same ownership rule as a single report, whatever the store's tenant filter returned.
    private static ImportReport[] Visible(HttpContext context, IEnumerable<ImportReport> reports)
        => [.. reports
            .Where(report => OperationTenantAuthorization.CanAccess(context, report.TenantId))
            .Select(report => ForCaller(context, report))];

    private static ImportReport ForCaller(HttpContext context, ImportReport report)
        => AdminDataReadAuthority.CoversEveryLayer(context) ? report : report.WithoutSourceValues();

    private static int? QueryInt(HttpContext context, string name)
        => int.TryParse(context.Request.Query[name], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
}
