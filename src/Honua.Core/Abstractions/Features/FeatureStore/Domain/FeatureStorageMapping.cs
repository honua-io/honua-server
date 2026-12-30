// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FeatureStore.Domain;

public sealed record FeatureStorageMapping(
    string TableName,
    string? SchemaName = null,
    string? CatalogName = null,
    string? DatabaseName = null,
    string PrimaryKeyColumn = FieldNames.ObjectId,
    string? GeometryColumn = "geometry",
    int? StorageSrid = null,
    string? TemporalColumn = null,
    IReadOnlyDictionary<string, string>? ProviderOptions = null,
    string? AttributesColumn = null,
    string? LayerDiscriminatorColumn = null,
    int? LayerDiscriminatorValue = null)
{
    public const string SourceBackedOption = "sourceBacked";
    public const string LogicalSqlQueryTableName = "__honua_sql_query";

    public MetadataV2SqlQueryBinding? SqlQuery { get; init; }

    public bool IsSqlQuery => SqlQuery is not null;

    public IReadOnlyDictionary<string, string> ProviderOptions { get; init; } =
        ProviderOptions ?? new Dictionary<string, string>();

    public bool IsSourceBacked =>
        IsSqlQuery ||
        (ProviderOptions.TryGetValue(SourceBackedOption, out var value)
        && bool.TryParse(value, out var sourceBacked)
        && sourceBacked);

    public const string ManagedFeaturesTableName = "features";
    public const string DefaultManagedFeatureSchema = "honua";

    // The shared feature table the server writes, keyed by layer.
    public bool IsManagedFeatureTable => IsManagedFeatureTableInSchema(DefaultManagedFeatureSchema);

    public bool IsManagedFeatureTableInSchema(string? managedSchema) =>
        !IsSqlQuery
        && ManagedFeaturesTableName.Equals(TableName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(AttributesColumn, "attributes", StringComparison.OrdinalIgnoreCase)
        && string.Equals(LayerDiscriminatorColumn, "layer_id", StringComparison.OrdinalIgnoreCase)
        && (string.IsNullOrWhiteSpace(SchemaName)
            || (!string.IsNullOrWhiteSpace(managedSchema)
                && string.Equals(SchemaName.Trim(), managedSchema.Trim(), StringComparison.OrdinalIgnoreCase)));

    // A managed write against a layer published over an arbitrary source table is not readable back, so the protocols must refuse it.
    public bool SupportsManagedWrites => SupportsManagedWritesInSchema(DefaultManagedFeatureSchema);

    public bool SupportsManagedWritesInSchema(string? managedSchema) =>
        !IsSqlQuery && (!IsSourceBacked || (IsManagedFeatureTableInSchema(managedSchema) && LayerDiscriminatorValue.HasValue));

    // Read by the server's own store: not published from a customer source and not reached through a data connection.
    public static bool IsServerManagedTable(MetadataV2Object resource, MetadataV2StorageBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.StorageType != MetadataV2StorageType.RelationalTable
            || !string.IsNullOrWhiteSpace(binding.ConnectionId))
        {
            return false;
        }

        try
        {
            var mapping = FromMetadata(resource, binding);
            return !mapping.IsSourceBacked;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public string QualifiedName
    {
        get
        {
            string[] parts =
            [
                DatabaseName ?? string.Empty,
                CatalogName ?? string.Empty,
                SchemaName ?? string.Empty,
                TableName
            ];

            return string.Join(".", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    public static FeatureStorageMapping FromMetadata(
        MetadataV2Object resource,
        MetadataV2StorageBinding storageBinding)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(storageBinding);

        if (storageBinding.StorageType is not (MetadataV2StorageType.RelationalTable
            or MetadataV2StorageType.SqlView
            or MetadataV2StorageType.SqlQuery))
        {
            throw new InvalidOperationException(
                $"Storage binding '{storageBinding.Metadata.Id}' is '{storageBinding.StorageType}', not relational feature storage.");
        }

        var providerOptions = ReadStringOptions(storageBinding.Options);
        var sqlQuery = ResolveRequiredSqlQueryBinding(storageBinding, providerOptions);
        var (schemaName, effectiveTableName) = ResolveEffectiveRelation(resource, storageBinding, sqlQuery);

        var mapping = new FeatureStorageMapping(
            TableName: effectiveTableName,
            SchemaName: schemaName,
            CatalogName: storageBinding.ReadStringOption("catalogName")
                ?? storageBinding.ReadStringOption("catalog"),
            DatabaseName: storageBinding.ReadStringOption("databaseName")
                ?? storageBinding.ReadStringOption("database"),
            PrimaryKeyColumn: storageBinding.ReadStringOption("primaryKeyColumn")
                ?? resource.FindPrimaryIdField()?.Name
                ?? FieldNames.ObjectId,
            GeometryColumn: storageBinding.ReadStringOption("geometryColumn")
                ?? resource.FindPrimaryGeometryField()?.Name,
            StorageSrid: storageBinding.ReadIntOption("storageSrid")
                ?? storageBinding.ReadIntOption("srid")
                ?? resource.Spatial?.StorageCrs?.ResolveSrid()
                ?? resource.ReadSrid(),
            TemporalColumn: storageBinding.ReadStringOption("temporalColumn"),
            AttributesColumn: sqlQuery is not null ? null : storageBinding.ReadStringOption("attributesColumn"),
            // When the binding advertises a layer-discriminator column (set for layers that
            // share a single physical table, e.g. the shared `features` table keyed by
            // `layer_id`), carry the column name and the bound layer's id so the reader can
            // constrain every query to this layer's rows. The value comes from the binding's
            // StorageLayerId — the same integer the runtime queries by.
            LayerDiscriminatorColumn: sqlQuery is not null ? null : storageBinding.ReadStringOption("layerDiscriminatorColumn"),
            LayerDiscriminatorValue: storageBinding.StorageLayerId,
            ProviderOptions: providerOptions)
        {
            SqlQuery = sqlQuery
        };

        var errors = mapping.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Storage binding '{storageBinding.Metadata.Id}' has an invalid feature storage mapping: {string.Join("; ", errors)}");
        }

        return mapping;
    }

    private static MetadataV2SqlQueryBinding? ResolveRequiredSqlQueryBinding(
        MetadataV2StorageBinding storageBinding,
        Dictionary<string, string> providerOptions)
    {
        if (storageBinding.StorageType != MetadataV2StorageType.SqlQuery)
        {
            return null;
        }

        var sqlQuery = storageBinding.SqlQuery
            ?? throw new InvalidOperationException(
                $"Storage binding '{storageBinding.Metadata.Id}' has storageType 'sql-query' without a valid sqlQuery definition.");
        providerOptions[SourceBackedOption] = "true";
        return sqlQuery;
    }

    private static (string? SchemaName, string TableName) ResolveEffectiveRelation(
        MetadataV2Object resource,
        MetadataV2StorageBinding storageBinding,
        MetadataV2SqlQueryBinding? sqlQuery)
    {
        var (schemaName, tableName) = storageBinding.ResolveRelationalTable();
        if (sqlQuery is null)
        {
            return (schemaName, tableName ?? string.Empty);
        }

        var effectiveTable = string.IsNullOrWhiteSpace(tableName)
            ? (string.IsNullOrWhiteSpace(resource.Metadata.Name) ? LogicalSqlQueryTableName : resource.Metadata.Name)
            : tableName;
        return (null, effectiveTable);
    }

    // Rows keep their attributes in one JSONB document beside the physical key, as in the managed store.
    public bool StoresAttributesAsDocument => !string.IsNullOrWhiteSpace(AttributesColumn);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (!IsSqlQuery && string.IsNullOrWhiteSpace(TableName))
        {
            errors.Add("Storage table or view name cannot be empty");
        }

        if (SqlQuery is not null)
        {
            errors.AddRange(SqlQueryTemplateCompiler.Validate(SqlQuery));
        }

        if (string.IsNullOrWhiteSpace(PrimaryKeyColumn))
        {
            errors.Add("Storage primary key column cannot be empty");
        }

        if (StorageSrid is <= 0)
        {
            errors.Add("Storage SRID must be positive when provided");
        }

        return errors;
    }

    private static Dictionary<string, string> ReadStringOptions(IReadOnlyDictionary<string, JsonElement> options)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in options)
        {
            values[option.Key] = option.Value.ValueKind == JsonValueKind.String
                ? option.Value.GetString() ?? string.Empty
                : option.Value.ToString();
        }

        return values;
    }
}
