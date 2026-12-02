// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerAuthoringEndpoints
{
    private sealed record PublishedTableLayer(int StorageLayerId, string ResourceId, string LayerName);

    private static async Task<IResult> HandleGetForeignKeys(
        int storageLayerId,
        HttpContext context,
        [FromServices] IMetadataV2GraphStore graphStore,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var (resource, error) = ResolveRelationshipResource(storageLayerId, snapshot, context);
        if (error is not null || resource is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                error ?? $"Layer {storageLayerId} was not found.");
        }

        var tableResolution = AdminLayerTableTargetResolver.ResolvePostgresTable(snapshot, resource, storageLayerId);
        if (tableResolution.Target is null)
        {
            return Results.Json(
                ApiResponse<LayerForeignKeysResponse>.CreateSuccess(new LayerForeignKeysResponse
                {
                    StorageLayerId = storageLayerId,
                    ForeignKeys = Array.Empty<LayerForeignKeyCandidate>(),
                }),
                LayerAuthoringJsonContext.Default.ApiResponseLayerForeignKeysResponse);
        }

        var introspection = context.RequestServices.GetService<ILayerTableIntrospectionService>();
        if (introspection is null)
        {
            return Results.Json(
                ApiResponse<LayerForeignKeysResponse>.CreateSuccess(new LayerForeignKeysResponse
                {
                    StorageLayerId = storageLayerId,
                    SchemaName = tableResolution.Target.SchemaName,
                    TableName = tableResolution.Target.TableName,
                    ForeignKeys = Array.Empty<LayerForeignKeyCandidate>(),
                }),
                LayerAuthoringJsonContext.Default.ApiResponseLayerForeignKeysResponse);
        }

        IReadOnlyList<IntrospectedForeignKey> foreignKeys;
        try
        {
            foreignKeys = await introspection.GetForeignKeysAsync(tableResolution.Target, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                ex.Message);
        }

        var candidates = BuildForeignKeyCandidates(
            resource,
            tableResolution.Target,
            foreignKeys,
            snapshot,
            context);

        return Results.Json(
            ApiResponse<LayerForeignKeysResponse>.CreateSuccess(new LayerForeignKeysResponse
            {
                StorageLayerId = storageLayerId,
                SchemaName = tableResolution.Target.SchemaName,
                TableName = tableResolution.Target.TableName,
                ForeignKeys = candidates,
            }),
            LayerAuthoringJsonContext.Default.ApiResponseLayerForeignKeysResponse);
    }

    internal static LayerForeignKeyCandidate[] BuildForeignKeyCandidates(
        MetadataV2Object resource,
        LayerTableIntrospectionTarget sourceTarget,
        IReadOnlyList<IntrospectedForeignKey> foreignKeys,
        MetadataV2GraphSnapshot snapshot,
        HttpContext context)
    {
        if (foreignKeys.Count == 0)
        {
            return Array.Empty<LayerForeignKeyCandidate>();
        }

        var tableLookup = BuildPublishedTableLookup(sourceTarget, snapshot, context);
        var sourceDisplayName = string.IsNullOrWhiteSpace(resource.Metadata.Title)
            ? resource.Metadata.Name
            : resource.Metadata.Title;

        var candidates = new List<LayerForeignKeyCandidate>(foreignKeys.Count);
        foreach (var fk in foreignKeys)
        {
            var key = NormalizeTableKey(fk.RelatedSchemaName, fk.RelatedTableName);
            tableLookup.TryGetValue(key, out var matchedLayer);

            var alreadyConfigured = matchedLayer is not null
                && resource.Relationships.Any(rel =>
                    string.Equals(rel.RelatedResourceId, matchedLayer.ResourceId, StringComparison.Ordinal)
                    && string.Equals(rel.OriginField, fk.OriginField, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(rel.DestinationField, fk.DestinationField, StringComparison.OrdinalIgnoreCase));

            var relatedDisplayName = matchedLayer?.LayerName ?? fk.RelatedTableName;
            candidates.Add(new LayerForeignKeyCandidate
            {
                ConstraintName = fk.ConstraintName,
                Direction = fk.IsIncoming ? "incoming" : "outgoing",
                OriginField = fk.OriginField,
                DestinationField = fk.DestinationField,
                RelatedSchemaName = fk.RelatedSchemaName,
                RelatedTableName = fk.RelatedTableName,
                RelatedStorageLayerId = matchedLayer?.StorageLayerId,
                RelatedLayerName = matchedLayer?.LayerName,
                SuggestedRole = fk.IsIncoming ? "origin" : "destination",
                SuggestedCardinality = "one-to-many",
                SuggestedName = $"{sourceDisplayName} to {relatedDisplayName}",
                AlreadyConfigured = alreadyConfigured,
            });
        }

        return candidates.ToArray();
    }

    private static Dictionary<(string Schema, string Table), PublishedTableLayer> BuildPublishedTableLookup(
        LayerTableIntrospectionTarget sourceTarget,
        MetadataV2GraphSnapshot snapshot,
        HttpContext context)
    {
        var result = new Dictionary<(string Schema, string Table), PublishedTableLayer>();

        foreach (var candidate in snapshot.Graph.Resources)
        {
            if (candidate.Type is not (MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table))
            {
                continue;
            }

            if (!ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, candidate))
            {
                continue;
            }

            var candidateLayerId = snapshot.ResolveStorageLayerId(candidate);
            if (candidateLayerId is not { } resolvedLayerId)
            {
                continue;
            }

            var binding = AdminLayerTableTargetResolver.FindStorageBinding(snapshot, candidate, resolvedLayerId);
            if (binding is null || binding.StorageType != MetadataV2StorageType.RelationalTable)
            {
                continue;
            }

            if (!IsSameConnection(sourceTarget, binding, snapshot))
            {
                continue;
            }

            FeatureStorageMapping mapping;
            try
            {
                mapping = FeatureStorageMapping.FromMetadata(candidate, binding);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            if (AdminLayerTableTargetResolver.IsManagedJsonbStorage(mapping))
            {
                continue;
            }

            var key = NormalizeTableKey(
                string.IsNullOrWhiteSpace(mapping.SchemaName) ? "public" : mapping.SchemaName,
                mapping.TableName);
            var layerName = string.IsNullOrWhiteSpace(candidate.Metadata.Title)
                ? candidate.Metadata.Name
                : candidate.Metadata.Title;
            var entry = new PublishedTableLayer(resolvedLayerId, candidate.Metadata.Id, layerName);

            if (!result.TryGetValue(key, out var existing) || entry.StorageLayerId < existing.StorageLayerId)
            {
                result[key] = entry;
            }
        }

        return result;
    }

    private static bool IsSameConnection(
        LayerTableIntrospectionTarget sourceTarget,
        MetadataV2StorageBinding candidateBinding,
        MetadataV2GraphSnapshot snapshot)
    {
        var candidateConnection = string.IsNullOrWhiteSpace(candidateBinding.ConnectionId)
            ? null
            : snapshot.Graph.Connections.FirstOrDefault(c =>
                string.Equals(c.Metadata.Id, candidateBinding.ConnectionId, StringComparison.OrdinalIgnoreCase));

        var candidateIsManaged = candidateConnection is { Type: MetadataV2ConnectionType.Managed }
            || string.IsNullOrWhiteSpace(candidateBinding.ConnectionId)
            || string.Equals(candidateBinding.ConnectionId, "managed", StringComparison.OrdinalIgnoreCase);

        if (sourceTarget.IsManagedConnection && candidateIsManaged)
        {
            return true;
        }

        if (sourceTarget.IsManagedConnection || candidateIsManaged)
        {
            return false;
        }

        return string.Equals(sourceTarget.ConnectionId, candidateBinding.ConnectionId, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Schema, string Table) NormalizeTableKey(string schema, string table)
        => (schema.Trim().ToLowerInvariant(), table.Trim().ToLowerInvariant());
}
