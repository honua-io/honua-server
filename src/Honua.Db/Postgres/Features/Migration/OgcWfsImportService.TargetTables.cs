// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class OgcWfsImportService
{
    private static WfsTargetTables CreateTargetTables(
        OgcWfsImportRequest request, string targetSchema, MigrationSourceInventoryArtifact inventory)
    {
        var published = SelectResources(inventory, requestedFeatureTypes: null).Resources.Select(resource => resource.Name);
        return new WfsTargetTables(new Uri(request.ServiceUrl, UriKind.Absolute), targetSchema, WfsTargetTableNames.ByFeatureType(published))
        {
            FormerServiceUri = string.IsNullOrWhiteSpace(request.MovedFromServiceUrl) ? null : new Uri(request.MovedFromServiceUrl, UriKind.Absolute)
        };
    }

    private async Task<WfsTargetTable> ResolveTargetTableAsync(
        WfsTargetTables targetTables, string featureType, CancellationToken cancellationToken)
    {
        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var recorded = await ImportSourceScopes.ReadAsync(lease.Connection, targetTables.Schema, cancellationToken).ConfigureAwait(false);
        return targetTables.Resolve(featureType, recorded);
    }

    // A plan is still useful when the database cannot be read, so it says which part was not checked.
    private async Task<WfsTargetTable> PlanTargetTableAsync(
        WfsTargetTables targetTables, string featureType, CancellationToken cancellationToken)
    {
        try
        {
            return await ResolveTargetTableAsync(targetTables, featureType, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            Log.TargetTableNotChecked(_logger, featureType, ex);
            return targetTables.Resolve(featureType, []) with
            {
                Warning = "The target table name could not be checked against earlier imports, so the import may use another table."
            };
        }
    }
}
