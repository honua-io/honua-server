// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

// Suggests relationships from the foreign keys declared on a layer's table. Related tables are matched to the
// layers this administrator can see on the same database.
internal static partial class AdminLayerAuthoringEndpoints
{
    private sealed record PublishedTableLayer(int StorageLayerId, string ResourceId, string LayerName);

    private static async Task<IResult> HandleGetForeignKeys(
        int storageLayerId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] ILayerTableIntrospectionService? introspection,
        [FromServices] ILogger<AdminLayerAuthoringEndpointsLog> logger)
    {
        var layerResult = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, context.RequestAborted).ConfigureAwait(false);
        if (layerResult.Problem != null || layerResult.Resource == null)
        {
            return layerResult.Problem!;
        }

        var snapshot = await graphStore.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var table = AdminLayerTableTargetResolver.ResolvePostgresTable(snapshot, layerResult.Resource, storageLayerId).Target;
        if (table is null || introspection is null)
        {
            return ForeignKeysResponse(new LayerForeignKeysResponse { StorageLayerId = storageLayerId });
        }

        IReadOnlyList<IntrospectedForeignKey> foreignKeys;
        try
        {
            foreignKeys = await introspection.GetForeignKeysAsync(table, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException)
        {
            AdminLayerAuthoringLog.ForeignKeyIntrospectionFailed(logger, storageLayerId, ex);
            return ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status503ServiceUnavailable, "The layer's database could not be read to list its foreign keys.");
        }

        return ForeignKeysResponse(new LayerForeignKeysResponse
        {
            StorageLayerId = storageLayerId,
            SchemaName = table.SchemaName,
            TableName = table.TableName,
            ForeignKeys = BuildForeignKeyCandidates(layerResult.Resource, table, foreignKeys, PublishedTablesOnSameDatabase(table, snapshot, context)),
        });
    }

    private static IResult ForeignKeysResponse(LayerForeignKeysResponse response)
        => Results.Json(
            ApiResponse<LayerForeignKeysResponse>.CreateSuccess(response),
            LayerAuthoringJsonContext.Default.ApiResponseLayerForeignKeysResponse);

    internal static LayerForeignKeyCandidate[] BuildForeignKeyCandidates(
        MetadataV2Object resource,
        LayerTableIntrospectionTarget table,
        IReadOnlyList<IntrospectedForeignKey> foreignKeys,
        IReadOnlyDictionary<(string Schema, string Table), PublishedTableLayer> publishedTables)
    {
        var sourceName = DisplayName(resource);
        return [.. foreignKeys.Select(foreignKey =>
        {
            publishedTables.TryGetValue(TableKey(foreignKey.RelatedSchemaName, foreignKey.RelatedTableName), out var related);
            var incoming = foreignKey.Direction == ForeignKeyDirection.Incoming;
            return new LayerForeignKeyCandidate
            {
                ConstraintName = foreignKey.ConstraintName,
                Direction = incoming ? "incoming" : "outgoing",
                OriginField = foreignKey.OriginField,
                DestinationField = foreignKey.DestinationField,
                RelatedSchemaName = foreignKey.RelatedSchemaName,
                RelatedTableName = foreignKey.RelatedTableName,
                RelatedStorageLayerId = related?.StorageLayerId,
                RelatedLayerName = related?.LayerName,
                SuggestedRole = incoming ? "origin" : "destination",
                SuggestedCardinality = "one-to-many",
                SuggestedName = $"{sourceName} to {related?.LayerName ?? foreignKey.RelatedTableName}",
                AlreadyConfigured = related is not null && IsConfigured(resource, related, foreignKey),
            };
        })];
    }

    private static bool IsConfigured(MetadataV2Object resource, PublishedTableLayer related, IntrospectedForeignKey foreignKey)
        => resource.Relationships.Any(relationship =>
            string.Equals(relationship.RelatedResourceId, related.ResourceId, StringComparison.Ordinal)
            && string.Equals(relationship.OriginField, foreignKey.OriginField, StringComparison.OrdinalIgnoreCase)
            && string.Equals(relationship.DestinationField, foreignKey.DestinationField, StringComparison.OrdinalIgnoreCase));

    private static Dictionary<(string Schema, string Table), PublishedTableLayer> PublishedTablesOnSameDatabase(
        LayerTableIntrospectionTarget table, MetadataV2GraphSnapshot snapshot, HttpContext context)
    {
        var published = new Dictionary<(string Schema, string Table), PublishedTableLayer>();
        foreach (var candidate in snapshot.Graph.Resources.Where(candidate =>
                     candidate.Type is MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table
                     && ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, candidate)))
        {
            if (snapshot.ResolveStorageLayerId(candidate) is not { } layerId
                || AdminLayerTableTargetResolver.ResolvePostgresTable(snapshot, candidate, layerId).Target is not { } candidateTable
                || !string.Equals(candidateTable.ConnectionId, table.ConnectionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var key = TableKey(candidateTable.SchemaName, candidateTable.TableName);
            if (!published.TryGetValue(key, out var existing) || layerId < existing.StorageLayerId)
            {
                published[key] = new PublishedTableLayer(layerId, candidate.Metadata.Id, DisplayName(candidate));
            }
        }

        return published;
    }

    private static string DisplayName(MetadataV2Object resource)
        => string.IsNullOrWhiteSpace(resource.Metadata.Title) ? resource.Metadata.Name : resource.Metadata.Title;

    private static (string Schema, string Table) TableKey(string schema, string table)
        => (schema.Trim().ToLowerInvariant(), table.Trim().ToLowerInvariant());
}
