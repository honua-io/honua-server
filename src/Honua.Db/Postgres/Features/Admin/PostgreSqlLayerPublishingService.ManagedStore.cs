// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: managed feature store publication.
//
// A layer published with LayerStorageMode.Managed copies its source rows into the shared
// managed `features` table and binds every protocol to that table, so the managed feature
// writer and the serving readers use one storage and an accepted edit reads back.
// Source-backed layers keep reading their live source table and stay
// read-only, because the managed writer cannot write through them. This
// partial holds the storage descriptor, the managed field projection and the publish-time
// capability contract that ties edit tokens to managed storage.

using System.Buffers;
using System.Text;
using System.Text.Json;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string ManagedFeaturesTableName = "features";
    private const string ManagedPrimaryKeyColumn = "objectid";
    private const string ManagedGeometryColumn = "geometry";
    private const string ManagedLayerDiscriminatorColumn = "layer_id";

    private const string SourceStorageModeName = "source";
    private const string ManagedStorageModeName = "managed";
    private const string QueryCapability = "Query";

    private static readonly string[] _publicationCapabilityTokens =
    [
        QueryCapability,
        "Extract",
        MetadataV2EditCapabilities.Create,
        MetadataV2EditCapabilities.Update,
        MetadataV2EditCapabilities.Delete,
        MetadataV2EditCapabilities.Editing
    ];

    private static readonly string[] _editCapabilityTokens =
    [
        MetadataV2EditCapabilities.Create,
        MetadataV2EditCapabilities.Update,
        MetadataV2EditCapabilities.Delete,
        MetadataV2EditCapabilities.Editing
    ];

    private static IReadOnlyList<string> ResolvePublicationCapabilities(
        IReadOnlyList<string>? requested,
        bool managedStore)
    {
        if (requested is null || requested.Count == 0)
        {
            return _defaultCapabilities;
        }

        var resolved = new List<string>(requested.Count);
        foreach (var trimmed in requested.Select(token => token?.Trim()))
        {
            var canonical = string.IsNullOrEmpty(trimmed)
                ? null
                : Array.Find(
                    _publicationCapabilityTokens,
                    known => known.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    $"Capability '{trimmed}' is not supported. Supported capabilities: {string.Join(", ", _publicationCapabilityTokens)}.");
            }

            if (!resolved.Contains(canonical))
            {
                resolved.Add(canonical);
            }
        }

        if (!resolved.Contains(QueryCapability))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Capabilities must include Query.");
        }

        if (!managedStore && resolved.Exists(capability => Array.IndexOf(_editCapabilityTokens, capability) >= 0))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Edit capabilities (Create, Update, Delete, Editing) require storageMode managed. A layer served from its source table cannot be edited through the server.");
        }

        return resolved;
    }

    private static List<LayerFieldInsert> BuildManagedLayerFields(
        List<ColumnInfo> selectedColumns,
        ColumnInfo? sourcePrimaryKeyColumn,
        string? sourceGeometryColumn,
        IReadOnlyDictionary<string, MetadataV2FieldDomain> fieldDomains)
    {
        var fields = new List<LayerFieldInsert>
        {
            new(ManagedPrimaryKeyColumn, MetadataV2FieldType.Integer, null, false, null)
        };

        foreach (var column in SelectManagedAttributeColumns(selectedColumns, sourcePrimaryKeyColumn, sourceGeometryColumn))
        {
            var isSourceKey = IsSourceKey(column, sourcePrimaryKeyColumn);
            fields.Add(new LayerFieldInsert(
                column.Name,
                MapPostgresType(column.DataType),
                column.MaxLength,
                isSourceKey || column.IsNullable,
                null,
                Domain: fieldDomains.TryGetValue(column.Name, out var domain) ? domain : null)
            { SourceTitle = column.SourceName });
        }

        fields.Add(new LayerFieldInsert(
            ManagedGeometryColumn,
            MetadataV2FieldType.Geometry,
            null,
            true,
            "Geometry"));

        return fields;
    }

    private static List<ColumnInfo> SelectManagedAttributeColumns(
        List<ColumnInfo> selectedColumns,
        ColumnInfo? sourcePrimaryKeyColumn,
        string? sourceGeometryColumn)
    {
        var attributes = new List<ColumnInfo>(selectedColumns.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in selectedColumns)
        {
            if (string.Equals(column.Name, sourceGeometryColumn, StringComparison.OrdinalIgnoreCase)
                || !seen.Add(column.Name))
            {
                continue;
            }

            if (string.Equals(column.Name, ManagedPrimaryKeyColumn, StringComparison.OrdinalIgnoreCase)
                || string.Equals(column.Name, ManagedGeometryColumn, StringComparison.OrdinalIgnoreCase))
            {
                if (IsSourceKey(column, sourcePrimaryKeyColumn))
                {
                    continue;
                }

                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    $"Field '{column.Name}' uses a column name the managed feature store reserves. Leave it out of fields to publish into managed storage.");
            }

            attributes.Add(column);
        }

        return attributes;
    }

    private static bool IsSourceKey(ColumnInfo column, ColumnInfo? sourcePrimaryKeyColumn)
        => sourcePrimaryKeyColumn is not null
            && string.Equals(column.Name, sourcePrimaryKeyColumn.Name, StringComparison.OrdinalIgnoreCase);

    private static string? ResolveManagedSourceKeyForValidation(
        List<ColumnInfo> columns,
        string? requestedPrimaryKey,
        string? primaryKeyName,
        List<TablePublishValidationCheck> checks)
    {
        var requested = requestedPrimaryKey?.Trim();
        if (!string.IsNullOrEmpty(requested)
            && !columns.Exists(column => string.Equals(column.Name, requested, StringComparison.OrdinalIgnoreCase)))
        {
            checks.Add(Error(
                "primary-key",
                $"Primary key field '{requested}' was not found on the source table.",
                requested,
                null));
            return requested;
        }

        checks.Add(Pass(
            "primary-key",
            "Managed-store publications assign their own object ids; the source key is kept as an ordinary attribute."));
        return primaryKeyName;
    }

    // Another role on the same database can have a different search path, so the publishing
    // connection must check the exact table the server resolved rather than resolve the bare
    // name again.
    private string ResolveManagedStoreTableName(string? serverSchema = null)
        => ServerFeatureTable.Qualify(ConfiguredFeatureSchema);

    private async Task<ServerFeatureTableIdentity> CaptureManagedStoreIdentityAsync(CancellationToken cancellationToken)
        => _serverFeatureTable is null
            ? new ServerFeatureTableIdentity(null)
            : await _serverFeatureTable.CaptureAsync(cancellationToken).ConfigureAwait(false);

    private async Task VerifyManagedStoreConnectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken,
        ServerFeatureTableIdentity? capturedIdentity = null)
    {
        if (_serverFeatureTable is null)
        {
            return;
        }

        var serverIdentity = capturedIdentity ?? await CaptureManagedStoreIdentityAsync(cancellationToken).ConfigureAwait(false);

        string? publishIdentity;
        await using (var command = new NpgsqlCommand(ServerFeatureTable.IdentitySql, connection, transaction))
        {
            command.Parameters.AddWithValue("table", ResolveManagedStoreTableName(serverIdentity.Schema));
            publishIdentity = (await ServerFeatureTable.ReadIdentityAsync(command, cancellationToken).ConfigureAwait(false)).Value;
        }

        if (publishIdentity is null || !string.Equals(publishIdentity, serverIdentity.Value, StringComparison.Ordinal))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "storageMode managed needs a connection to the server's own feature database; this connection does not reach the managed features table the server writes.");
        }
    }

    private PublishedLayerStorage BuildManagedStoreStorage(
        string featuresSchema,
        int layerSrid,
        (string Schema, string Table) source) => PublishedLayerStorage.ForManagedStore(new ManagedStoreSpec
        {
            FeaturesSchema = featuresSchema,
            WriterSchema = ConfiguredFeatureSchema,
            LayerSrid = layerSrid,
            SourceSchema = source.Schema,
            SourceTable = source.Table
        });

    private sealed record ManagedStoreSpec
    {
        public required string FeaturesSchema { get; init; }
        public string? WriterSchema { get; init; }
        public required int LayerSrid { get; init; }
        public required string SourceSchema { get; init; }
        public required string SourceTable { get; init; }
    }

    private static string BuildManagedStoreStorageOptions(string sourceSchema, string sourceTable)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("managedStore", "true");
            writer.WriteString("sourceSchema", sourceSchema);
            writer.WriteString("sourceTable", sourceTable);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private sealed record SqlQueryStorageSpec
    {
        public required string Schema { get; init; }
        public required string Table { get; init; }
        public required string PrimaryKeyColumn { get; init; }
        public string? GeometryColumn { get; init; }
        public required int StorageSrid { get; init; }
        public required MetadataV2SqlQueryBinding SqlQuery { get; init; }
    }

    private sealed record PublishedLayerStorage(
        string Schema,
        string? BindingSchemaName,
        string Table,
        string PrimaryKeyColumn,
        string? GeometryColumn,
        int StorageSrid,
        string StorageOptionsJson,
        bool IsManagedStore,
        IReadOnlyList<string>? SmallintColumns = null)
    {
        public MetadataV2StorageType StorageType { get; init; } = MetadataV2StorageType.RelationalTable;

        public MetadataV2SqlQueryBinding? SqlQuery { get; init; }

        public static PublishedLayerStorage ForSqlQuery(SqlQueryStorageSpec spec)
            => new(
                spec.Schema,
                BindingSchemaName: null,
                spec.Table,
                spec.PrimaryKeyColumn,
                spec.GeometryColumn,
                spec.StorageSrid,
                SourceBackedStorageOptionsJson,
                IsManagedStore: false)
            {
                StorageType = MetadataV2StorageType.SqlQuery,
                SqlQuery = spec.SqlQuery
            };

        public static PublishedLayerStorage ForSourceTable(
            string schema,
            string table,
            string primaryKeyColumn,
            string? geometryColumn,
            int storageSrid,
            IReadOnlyList<string>? smallintColumns = null)
            => new(
                schema,
                schema,
                table,
                primaryKeyColumn,
                geometryColumn,
                storageSrid,
                SourceBackedStorageOptionsJson,
                IsManagedStore: false,
                SmallintColumns: smallintColumns);

        // Materialization transforms every geometry to the layer SRID, so managed rows are
        // stored in it.
        public static PublishedLayerStorage ForManagedStore(ManagedStoreSpec spec)
            => new(
                spec.FeaturesSchema,
                spec.WriterSchema,
                ManagedFeaturesTableName,
                ManagedPrimaryKeyColumn,
                ManagedGeometryColumn,
                spec.LayerSrid,
                BuildManagedStoreStorageOptions(spec.SourceSchema, spec.SourceTable),
                IsManagedStore: true);
    }
}
