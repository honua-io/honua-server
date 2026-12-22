// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal sealed record ImportDestination
{
    public required IServiceProvider Services { get; init; }

    public required JobSecurityContext? Submitter { get; init; }

    public required string Schema { get; init; }

    public required string TableName { get; init; }
}

// An import replaces every row of its table, so a table that already backs a catalog layer may be
// reloaded only by a submitter who may insert into and delete from that layer.
internal static class ImportDestinationAccess
{
    private static readonly AuthorizationOperation[] ReplaceOperations =
        [AuthorizationOperation.Insert, AuthorizationOperation.Delete];

    internal static async Task<string?> FindDenialAsync(ImportDestination destination, CancellationToken cancellationToken)
    {
        if (destination.Submitter is null)
        {
            return "this job carries no submitter security context, so its destination cannot be authorized.";
        }

        if (destination.Services.GetService<IMetadataV2GraphProvider>() is not { } metadataProvider)
        {
            return "the catalog metadata provider is not configured in this deployment, so the destination cannot be authorized.";
        }

        var snapshot = await metadataProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var principal = JobSecurityContextCapture.Restore(destination.Submitter);
        foreach (var layerId in LayersReloadedBy(snapshot, destination))
        {
            var denied = await CatalogLayerWriteAccess.FindDeniedOperationAsync(
                new LayerWriteRequest
                {
                    Services = destination.Services,
                    Principal = principal,
                    LayerId = layerId,
                    Operations = ReplaceOperations
                },
                cancellationToken).ConfigureAwait(false);
            if (denied is { } operation)
            {
                return $"reloading the table behind an existing catalog layer needs {operation.ToString().ToLowerInvariant()} permission on that layer.";
            }
        }

        return null;
    }

    // Every layer published from a table the import can write, or from one of that table's
    // geometry-family views. The importer matches the schema name without regard to case.
    internal static IEnumerable<int> LayersReloadedBy(MetadataV2GraphSnapshot snapshot, ImportDestination destination)
    {
        var relations = ImportedTableNames.Candidates(destination.TableName)
            .SelectMany(GeometryFamilyViewNames.BoundRelations)
            .ToHashSet(StringComparer.Ordinal);
        return CatalogLayerWriteAccess.BoundLayers(snapshot)
            .Where(layer => string.Equals(layer.Schema, destination.Schema, StringComparison.OrdinalIgnoreCase)
                && relations.Contains(layer.Table))
            .Select(static layer => layer.LayerId)
            .Distinct();
    }
}
