// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal static class AdminLayerTableTargetResolver
{
    public sealed record Resolution(
        LayerTableIntrospectionTarget? Target,
        string? UnsupportedReason);

    public static Resolution ResolvePostgresTable(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        int storageLayerId)
    {
        var binding = FindStorageBinding(snapshot, resource, storageLayerId);
        if (binding is null)
        {
            return new(null, $"Layer {storageLayerId} has no storage binding.");
        }

        if (binding.StorageType != MetadataV2StorageType.RelationalTable)
        {
            return new(null, $"Layer {storageLayerId} uses '{binding.StorageType}' storage, not a relational PostGIS table.");
        }

        FeatureStorageMapping mapping;
        try
        {
            mapping = FeatureStorageMapping.FromMetadata(resource, binding);
        }
        catch (InvalidOperationException ex)
        {
            return new(null, ex.Message);
        }

        if (IsManagedJsonbStorage(mapping))
        {
            return new(null,
                "Layer uses Honua managed JSONB storage rather than a dedicated relational PostGIS table.");
        }

        MetadataV2Connection? connection = null;
        if (!string.IsNullOrWhiteSpace(binding.ConnectionId))
        {
            connection = snapshot.Graph.Connections.FirstOrDefault(candidate =>
                string.Equals(candidate.Metadata.Id, binding.ConnectionId, StringComparison.OrdinalIgnoreCase));
        }

        if (connection is not null && !IsPostgresProvider(connection.Provider))
        {
            return new(null,
                $"Table introspection is supported for PostgreSQL/PostGIS layers, not provider '{connection.Provider}'.");
        }

        var isManaged = connection is { Type: MetadataV2ConnectionType.Managed }
            || string.IsNullOrWhiteSpace(binding.ConnectionId)
            || string.Equals(binding.ConnectionId, "managed", StringComparison.OrdinalIgnoreCase);

        var schemaName = string.IsNullOrWhiteSpace(mapping.SchemaName) ? "public" : mapping.SchemaName.Trim();
        var tableName = mapping.TableName.Trim();

        return new(
            new LayerTableIntrospectionTarget(
                SchemaName: schemaName,
                TableName: tableName,
                ConnectionId: binding.ConnectionId,
                SecretRef: connection?.SecretRef,
                IsManagedConnection: isManaged),
            null);
    }

    public static MetadataV2StorageBinding? FindStorageBinding(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        int storageLayerId)
    {
        if (!string.IsNullOrWhiteSpace(resource.PrimaryStorageBindingId))
        {
            var primary = snapshot.Graph.StorageBindings.FirstOrDefault(binding =>
                string.Equals(binding.Metadata.Id, resource.PrimaryStorageBindingId, StringComparison.Ordinal));
            if (primary is not null)
            {
                return primary;
            }
        }

        return snapshot.Graph.StorageBindings.FirstOrDefault(binding =>
                   string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal)
                   && binding.StorageLayerId == storageLayerId)
               ?? snapshot.Graph.StorageBindings.FirstOrDefault(binding =>
                   string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal));
    }

    public static bool IsManagedJsonbStorage(FeatureStorageMapping mapping)
        => FeatureStorageMapping.ManagedFeaturesTableName.Equals(mapping.TableName, StringComparison.OrdinalIgnoreCase)
           && string.Equals(mapping.AttributesColumn, "attributes", StringComparison.OrdinalIgnoreCase)
           && string.Equals(mapping.LayerDiscriminatorColumn, "layer_id", StringComparison.OrdinalIgnoreCase);

    public static bool IsPostgresProvider(string? provider)
        => string.IsNullOrWhiteSpace(provider)
           || provider.Equals("postgres", StringComparison.OrdinalIgnoreCase)
           || provider.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
           || provider.Equals("postgis", StringComparison.OrdinalIgnoreCase)
           || provider.Equals("managed", StringComparison.OrdinalIgnoreCase);
}
