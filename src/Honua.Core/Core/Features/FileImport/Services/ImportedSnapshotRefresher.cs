// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.FileImport.Services;

internal static class ImportedSnapshotRefresher
{
    internal sealed record ImportedTable(string? Schema, string PhysicalTable);

    internal sealed record Refresh(IServiceProvider Services, Action<Exception> OnError);

    // A layer whose refresh failed still serves the rows from before the import, so the import reports failure.
    public static async Task<ImportResult> RefreshAsync(Refresh refresh, ImportResult imported, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imported);
        if (string.IsNullOrWhiteSpace(imported.Schema) || string.IsNullOrWhiteSpace(imported.PhysicalTableName))
        {
            return imported;
        }

        var refreshed = await RefreshAsync(refresh, new ImportedTable(imported.Schema, imported.PhysicalTableName), cancellationToken)
            .ConfigureAwait(false);
        if (refreshed)
        {
            return imported;
        }

        var failed = ImportFailureCodes.WithPublishedLayerNotRefreshed(imported);
        await RecordPublishedLayerNotRefreshedAsync(refresh, failed, CancellationToken.None).ConfigureAwait(false);
        return failed;
    }

    // Updates the saved import report after a post-import snapshot refresh fails so the import
    // surfaces in needs-attention and does not clear earlier failed reports for the same table.
    public static async Task RecordPublishedLayerNotRefreshedAsync(
        Refresh refresh, ImportResult failed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refresh);
        ArgumentNullException.ThrowIfNull(failed);
        if (refresh.Services.GetService<IImportReportStore>() is not { } store)
        {
            return;
        }

        var reportId = ResolveReportId(failed);
        if (string.IsNullOrWhiteSpace(reportId))
        {
            return;
        }

        try
        {
            var existing = await store.GetAsync(reportId, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                return;
            }

            var updated = existing with
            {
                Outcome = ImportReportOutcomes.SucceededWithIssues,
                ErrorCode = failed.ErrorCode ?? ImportFailureCodes.PublishedLayerNotRefreshed,
                ErrorMessage = failed.ErrorMessage,
            };
            await store.CompleteAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            refresh.OnError(ex);
        }
    }

    private static string? ResolveReportId(ImportResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.ReportId))
        {
            return result.ReportId;
        }

        const string prefix = ImportReportRoutes.Reports + "/";
        if (result.ReportUrl is { } url && url.StartsWith(prefix, StringComparison.Ordinal))
        {
            return Uri.UnescapeDataString(url[prefix.Length..]);
        }

        return null;
    }

    // Failures are reported to OnError and answered with false; cancellation is thrown. Only the schema and
    // physical table the import wrote are refreshed, so a same-named table elsewhere is untouched.
    public static async Task<bool> RefreshAsync(Refresh refresh, ImportedTable imported, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refresh);
        ArgumentNullException.ThrowIfNull(imported);
        var (services, onError) = refresh;

        if (services.GetService<ILayerPublishingService>() is not { } publishingService ||
            services.GetService<IDatabaseConnectionProvider>() is not { } connectionProvider)
        {
            return true;
        }

        IReadOnlyList<MaterializedFeatureRefreshResult> refreshed;
        try
        {
            refreshed = await publishingService.RefreshMaterializedFeaturesForSourceTableAsync(
                connectionProvider.GetConnectionString(),
                imported.Schema,
                imported.PhysicalTable,
                cancellationToken).ConfigureAwait(false);
        }
        catch (SnapshotRefreshIncompleteException partial)
        {
            await TryInvalidateRefreshedLayersAsync(refresh, partial.Committed, CancellationToken.None).ConfigureAwait(false);
            partial.ThrowIfCanceled();
            onError(partial);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onError(ex);
            return false;
        }

        return await TryInvalidateRefreshedLayersAsync(refresh, refreshed, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TryInvalidateRefreshedLayersAsync(
        Refresh refresh, IReadOnlyList<MaterializedFeatureRefreshResult> refreshed, CancellationToken cancellationToken)
    {
        try
        {
            await InvalidateRefreshedLayersAsync(refresh.Services, refreshed, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            refresh.OnError(ex);
            return false;
        }
    }

    // A refreshed layer serves new rows, so its cached responses and CDN copies are dropped as an edit's are.
    public static Task InvalidateRefreshedLayersAsync(
        IServiceProvider services,
        IReadOnlyList<MaterializedFeatureRefreshResult> refreshed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return InvalidateRefreshedLayersAsync(services.GetService<IEditedLayerCacheInvalidator>(), refreshed, cancellationToken);
    }

    public static async Task InvalidateRefreshedLayersAsync(
        IEditedLayerCacheInvalidator? invalidator,
        IReadOnlyList<MaterializedFeatureRefreshResult> refreshed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refreshed);
        if (invalidator is null)
        {
            return;
        }

        foreach (var layer in refreshed)
        {
            await invalidator.InvalidateEditedStorageLayerAsync(layer.StorageLayerId, cancellationToken).ConfigureAwait(false);
        }
    }
}
