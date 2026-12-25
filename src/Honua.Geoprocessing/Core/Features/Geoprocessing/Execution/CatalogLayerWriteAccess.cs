// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Http;

namespace Honua.Geoprocessing.Execution;

// Write access of a job's submitter to the catalog layer behind a physical table the job loads.
internal static class CatalogLayerWriteAccess
{
    // Every catalog layer stored in this table. A layer read through a view does not count: a load names its table.
    internal static IReadOnlyList<BoundLayer> FindExistingLayers(MetadataV2GraphSnapshot snapshot, string schema, string table)
        => BoundLayers(snapshot)
            .Where(layer => layer.StorageType == MetadataV2StorageType.RelationalTable
                && string.Equals(layer.Schema, schema, StringComparison.Ordinal)
                && string.Equals(layer.Table, table, StringComparison.Ordinal))
            .Distinct()
            .ToArray();

    // Every catalog layer stored in a relational table or view, with the schema and relation it reads.
    internal static IEnumerable<BoundLayer> BoundLayers(MetadataV2GraphSnapshot snapshot)
    {
        foreach (var binding in snapshot.Graph.StorageBindings)
        {
            if (binding.StorageType is not (MetadataV2StorageType.RelationalTable or MetadataV2StorageType.SqlView)
                || binding.StorageLayerId is not { } layerId)
            {
                continue;
            }

            if (!snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource))
            {
                continue;
            }

            FeatureStorageMapping mapping;
            try
            {
                mapping = FeatureStorageMapping.FromMetadata(resource, binding);
            }
            catch (InvalidOperationException)
            {
                // Not usable as relational feature storage (validation failure inside
                // FromMetadata) — cannot be the destination's existing layer.
                continue;
            }

            yield return new BoundLayer
            {
                Schema = string.IsNullOrEmpty(mapping.SchemaName) ? "public" : mapping.SchemaName,
                Table = mapping.TableName,
                DatasetId = resource.Metadata.Id,
                LayerId = layerId,
                StorageType = binding.StorageType
            };
        }
    }

    // The first operation the principal may not perform on the layer, or null when it may perform all of them.
    internal static async Task<AuthorizationOperation?> FindDeniedOperationAsync(
        LayerWriteRequest request, CancellationToken cancellationToken)
    {
        var evaluationContext = new DefaultHttpContext { RequestServices = request.Services, User = request.Principal };
        foreach (var operation in request.Operations)
        {
            var load = new LayerValidationHelpers.DatasetLoad(request.Layer.DatasetId, request.Layer.LayerId, operation);
            if (!await LayerValidationHelpers.MayLoadDatasetAsync(evaluationContext, load, cancellationToken).ConfigureAwait(false))
            {
                return operation;
            }
        }

        return null;
    }
}

internal sealed record LayerWriteRequest
{
    public required IServiceProvider Services { get; init; }

    public required ClaimsPrincipal Principal { get; init; }

    public required BoundLayer Layer { get; init; }

    public required IReadOnlyList<AuthorizationOperation> Operations { get; init; }
}

internal sealed record BoundLayer
{
    public required string Schema { get; init; }

    public required string Table { get; init; }

    public required string DatasetId { get; init; }

    public required int LayerId { get; init; }

    public required MetadataV2StorageType StorageType { get; init; }
}
