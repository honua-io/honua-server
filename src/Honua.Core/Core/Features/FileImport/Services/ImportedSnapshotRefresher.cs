// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.FileImport.Services;

internal static class ImportedSnapshotRefresher
{
    internal sealed record ImportedTable(string Schema, string PhysicalTable);

    internal sealed record Refresh(IServiceProvider Services, Action<Exception> OnError);

    public static Task RefreshAsync(Refresh refresh, ImportResult imported, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imported);
        return string.IsNullOrWhiteSpace(imported.Schema) || string.IsNullOrWhiteSpace(imported.PhysicalTableName)
            ? Task.CompletedTask
            : RefreshAsync(refresh, new ImportedTable(imported.Schema, imported.PhysicalTableName), cancellationToken);
    }

    // Snapshot refresh is best-effort: failures are reported and not thrown, except cancellation. Only the
    // schema and physical table the import wrote are refreshed, so a same-named table elsewhere is untouched.
    public static async Task RefreshAsync(Refresh refresh, ImportedTable imported, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refresh);
        var (services, onError) = refresh;

        if (services.GetService<ILayerPublishingService>() is not { } publishingService ||
            services.GetService<IDatabaseConnectionProvider>() is not { } connectionProvider)
        {
            return;
        }

        try
        {
            await publishingService.RefreshMaterializedFeaturesForSourceTableAsync(
                connectionProvider.GetConnectionString(),
                imported.Schema,
                imported.PhysicalTable,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            onError(ex);
        }
    }
}
