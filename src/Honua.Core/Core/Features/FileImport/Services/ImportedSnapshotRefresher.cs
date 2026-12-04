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

    public static Task RefreshAsync(
        IServiceProvider services,
        ImportResult imported,
        Action<Exception> onError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(imported);
        return string.IsNullOrWhiteSpace(imported.Schema) || string.IsNullOrWhiteSpace(imported.PhysicalTableName)
            ? Task.CompletedTask
            : RefreshAsync(services, new ImportedTable(imported.Schema, imported.PhysicalTableName), onError, cancellationToken);
    }

    // Snapshot refresh is best-effort: failures are reported and not thrown, except cancellation. Only the
    // schema and physical table the import wrote are refreshed, so a same-named table elsewhere is untouched.
    public static async Task RefreshAsync(
        IServiceProvider services,
        ImportedTable imported,
        Action<Exception> onError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(onError);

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
