// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

// Finds the PostgreSQL table a layer reads. A layer stored as rows of the managed feature store has no table of its own.
internal static class AdminLayerTableTargetResolver
{
    private const string DefaultSchema = "public";

    public sealed record Resolution(LayerTableIntrospectionTarget? Target, string? UnsupportedReason);

    public static Resolution ResolvePostgresTable(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource, int storageLayerId)
    {
        var binding = FindStorageBinding(snapshot, resource, storageLayerId);
        if (binding is null || binding.StorageType != MetadataV2StorageType.RelationalTable)
        {
            return new(null, $"Layer {storageLayerId} is not stored in a relational table.");
        }

        var connection = FindConnection(snapshot, binding);
        if (connection is not null && !IsPostgresProvider(connection.Provider))
        {
            return new(null, $"Layer {storageLayerId} is not stored in PostgreSQL.");
        }

        var mapping = TryMap(resource, binding);
        if (mapping is null || IsManagedFeatureStore(mapping))
        {
            return new(null, $"Layer {storageLayerId} keeps its features in the managed feature store, which has no table of its own.");
        }

        return new(new LayerTableIntrospectionTarget
        {
            SchemaName = string.IsNullOrWhiteSpace(mapping.SchemaName) ? DefaultSchema : mapping.SchemaName.Trim(),
            TableName = mapping.TableName.Trim(),
            ConnectionId = IsServerDatabase(connection, binding) ? null : binding.ConnectionId,
        }, null);
    }

    public static MetadataV2StorageBinding? FindStorageBinding(MetadataV2GraphSnapshot snapshot, MetadataV2Object resource, int storageLayerId)
    {
        var bindings = snapshot.Graph.StorageBindings;
        return bindings.FirstOrDefault(binding => string.Equals(binding.Metadata.Id, resource.PrimaryStorageBindingId, StringComparison.Ordinal))
            ?? bindings.FirstOrDefault(binding => IsBindingOf(binding, resource) && binding.StorageLayerId == storageLayerId)
            ?? bindings.FirstOrDefault(binding => IsBindingOf(binding, resource));
    }

    public static FeatureStorageMapping? TryMap(MetadataV2Object resource, MetadataV2StorageBinding binding)
    {
        try
        {
            return FeatureStorageMapping.FromMetadata(resource, binding);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsManagedFeatureStore(FeatureStorageMapping mapping)
        => FeatureStorageMapping.ManagedFeaturesTableName.Equals(mapping.TableName, StringComparison.OrdinalIgnoreCase)
           && string.Equals(mapping.AttributesColumn, "attributes", StringComparison.OrdinalIgnoreCase)
           && string.Equals(mapping.LayerDiscriminatorColumn, "layer_id", StringComparison.OrdinalIgnoreCase);

    public static bool IsServerDatabase(MetadataV2Connection? connection, MetadataV2StorageBinding binding)
        => connection is { Type: MetadataV2ConnectionType.Managed }
           || string.IsNullOrWhiteSpace(binding.ConnectionId)
           || string.Equals(binding.ConnectionId, "managed", StringComparison.OrdinalIgnoreCase);

    public static MetadataV2Connection? FindConnection(MetadataV2GraphSnapshot snapshot, MetadataV2StorageBinding binding)
        => string.IsNullOrWhiteSpace(binding.ConnectionId)
            ? null
            : snapshot.Graph.Connections.FirstOrDefault(candidate =>
                string.Equals(candidate.Metadata.Id, binding.ConnectionId, StringComparison.OrdinalIgnoreCase));

    private static bool IsBindingOf(MetadataV2StorageBinding binding, MetadataV2Object resource)
        => string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal);

    private static bool IsPostgresProvider(string? provider)
        => string.IsNullOrWhiteSpace(provider)
           || provider.Equals("postgres", StringComparison.OrdinalIgnoreCase)
           || provider.Equals("postgresql", StringComparison.OrdinalIgnoreCase)
           || provider.Equals("postgis", StringComparison.OrdinalIgnoreCase)
           || provider.Equals("managed", StringComparison.OrdinalIgnoreCase);
}
