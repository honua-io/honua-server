// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    public async Task<PublishedLayerSummary?> RewritePublishedLayerFieldsAsync(
        string connectionString,
        int layerId,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        if (!IsSafeIdentifier(request.Schema) || !IsSafeIdentifier(request.Table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema or table contains invalid characters.");
        }

        var layer = await ReadLayerFieldRewriteTargetAsync(connectionString, layerId, cancellationToken)
            .ConfigureAwait(false);
        if (layer is null
            || !string.Equals(layer.Schema, request.Schema, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(layer.Table, request.Table, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        await ValidateTenantAccessAsync(
                null,
                new HashSet<int> { layerId },
                new LayerStorageScope(request.ConnectionId),
                cancellationToken)
            .ConfigureAwait(false);

        var tableInfo = await ResolveTableInfoForValidationAsync(
                connectionString,
                request.Schema,
                request.Table,
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new LayerPublishingException(
                LayerPublishingErrorKind.NotFound,
                $"Table '{request.Schema}.{request.Table}' was not found.");

        var geometryColumn = string.IsNullOrWhiteSpace(request.GeometryColumn)
            ? tableInfo.GeometryColumn
            : request.GeometryColumn;
        var selectedColumns = ResolveSelectedColumns(tableInfo.Columns, request.Fields);
        if (selectedColumns.Count == 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "No fields selected for publishing.");
        }

        var primaryKeyName = ResolvePrimaryKeyName(selectedColumns, request.PrimaryKey ?? layer.PrimaryKey);
        var primaryKeyColumn = primaryKeyName is null
            ? null
            : selectedColumns.FirstOrDefault(column =>
                string.Equals(column.Name, primaryKeyName, StringComparison.OrdinalIgnoreCase));
        if (primaryKeyColumn is null)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Primary key is required.");
        }

        var primaryKeyType = MapPostgresType(primaryKeyColumn.DataType);
        if (primaryKeyType is not MetadataV2FieldType.Integer and not MetadataV2FieldType.BigInteger)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Primary key must be an integer column.");
        }

        var exactLayerDateTimeFields = await ReadExactLayerDateTimeFieldsAsync(connectionString, layerId, cancellationToken)
            .ConfigureAwait(false);
        var fields = WithPublishableFieldNames(
            WithExactFieldTypes(
                BuildLayerFields(selectedColumns, primaryKeyColumn, geometryColumn, request.FieldDomains),
                selectedColumns,
                PublishFieldTypePolicy.ForRewrite(request, exactLayerDateTimeFields, primaryKeyColumn.Name)),
            primaryKeyColumn.Name,
            []).Fields;
        var schemaFields = fields
            .Select(field => MapLayerFieldToMetadataV2(field, primaryKeyColumn.Name, geometryColumn))
            .ToArray();
        var geometryType = string.IsNullOrWhiteSpace(geometryColumn)
            ? null
            : string.IsNullOrWhiteSpace(request.GeometryType)
                ? tableInfo.GeometryType
                : request.GeometryType;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var sourceGeometry = new SourceGeometryColumn
        {
            Connection = connection,
            Schema = request.Schema,
            Table = request.Table,
            Column = geometryColumn,
        };
        await ApplySourceDimensionsAsync(request, sourceGeometry, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await ReplaceLayerFieldRowsAsync(connection, transaction, layerId, fields, cancellationToken)
            .ConfigureAwait(false);
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var mutation = await RetryMetadataGraphConflictAsync(() => RewritePublishedLayerGraphAsync(
                layerId,
                request,
                schemaFields,
                primaryKeyColumn.Name,
                geometryColumn,
                geometryType,
                sharedMetadataTransaction,
                cancellationToken))
            .ConfigureAwait(false);

        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(mutation, cancellationToken).ConfigureAwait(false);

        return new PublishedLayerSummary
        {
            StorageLayerId = layer.LayerId,
            LayerName = layer.LayerName,
            Description = layer.Description,
            Schema = layer.Schema,
            Table = layer.Table,
            GeometryType = layer.GeometryType,
            Srid = layer.Srid,
            PrimaryKey = primaryKeyColumn.Name,
            FieldCount = fields.Count,
            Enabled = layer.Enabled,
            ServiceName = NormalizeServiceName(request.ServiceName)
        };
    }

    internal static MetadataV2Object ApplyReplacementFieldMetadata(
        MetadataV2Object resource,
        IReadOnlyList<MetadataV2Field> schemaFields,
        LayerPublishRequest request,
        string primaryKey,
        string? geometryColumn,
        string? geometryType,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(schemaFields);
        ArgumentNullException.ThrowIfNull(request);
        var declared = new HashSet<string>(
            schemaFields.Select(static field => field.Name),
            StringComparer.OrdinalIgnoreCase);
        var inserts = schemaFields
            .Select(static field => new LayerFieldInsert(
                field.Name,
                field.Type,
                field.Length,
                field.Nullable,
                field.Description,
                Domain: field.Domain)
            { SourceColumn = field.SourceColumn })
            .ToList();

        var display = resource.Display;
        if (display is not null)
        {
            var displayField = declared.Contains(display.DisplayField ?? string.Empty)
                ? display.DisplayField
                : schemaFields.FirstOrDefault(field =>
                    field.Type is not MetadataV2FieldType.Geometry and not MetadataV2FieldType.Geography
                    && !string.Equals(field.Name, primaryKey, StringComparison.OrdinalIgnoreCase))?.Name;
            display = display with
            {
                DisplayField = displayField,
                HasZ = request.HasZ,
                HasM = request.HasM
            };
        }

        var spatial = resource.Spatial;
        var datasetKind = resource.TypeValue;
        if (string.IsNullOrWhiteSpace(geometryColumn))
        {
            spatial = null;
            if (datasetKind.Value == MetadataV2ObjectType.FeatureDataset)
            {
                datasetKind = MetadataV2ObjectType.Table;
            }
        }
        else if (spatial is not null)
        {
            var geometryKind = spatial.GeometryTypeValue;
            if (!string.IsNullOrWhiteSpace(geometryType))
            {
                geometryKind = MapMetadataV2GeometryType(NormalizeGeometryType(geometryType));
            }
            spatial = spatial with
            {
                PrimaryGeometryField = geometryColumn,
                GeometryTypeValue = geometryKind
            };
        }

        var temporal = resource.Temporal;
        if (temporal is not null)
        {
            var start = KeepTemporalField(schemaFields, temporal.StartTimeField);
            var end = KeepTemporalField(schemaFields, temporal.EndTimeField);
            var track = KeepDeclaredField(declared, temporal.TrackIdField);
            temporal = start is null && end is null && track is null
                ? null
                : temporal with { StartTimeField = start, EndTimeField = end, TrackIdField = track };
        }

        var previousEditing = resource.Editing;
        var globalId = ResolveReplacementGlobalId(schemaFields, request.GlobalIdField, previousEditing?.GlobalIdField);
        MetadataV2ObjectEditing? editing = previousEditing is null && globalId is null && !request.SupportsAttachments
            ? null
            : (previousEditing ?? new MetadataV2ObjectEditing { CanModify = false, SupportsRelatedRecords = false }) with
            {
                GlobalIdField = globalId,
                SupportsAttachments = request.SupportsAttachments || previousEditing?.SupportsAttachments == true,
                CreatorField = KeepDeclaredField(declared, previousEditing?.CreatorField),
                CreatedAtField = KeepDeclaredField(declared, previousEditing?.CreatedAtField),
                EditorField = KeepDeclaredField(declared, previousEditing?.EditorField),
                UpdatedAtField = KeepDeclaredField(declared, previousEditing?.UpdatedAtField)
            };

        var symbology = resource.Symbology3D;
        if (symbology is not null)
        {
            var rules = symbology.Rules
                .Where(rule => declared.Contains(rule.Attribute))
                .ToArray();
            if (rules.Length != symbology.Rules.Count)
            {
                symbology = symbology with { Rules = rules };
            }
        }

        var extrusion = resource.Extrusion;
        if (extrusion is not null && MetadataV2ExtrusionValidator.Validate(extrusion, schemaFields).Count > 0)
        {
            extrusion = null;
        }

        return resource with
        {
            Metadata = resource.Metadata with { UpdatedAt = now },
            TypeValue = datasetKind,
            SchemaFields = schemaFields,
            Spatial = spatial,
            Temporal = temporal,
            Display = display,
            Editing = editing,
            Subtypes = ResolveSubtypesForPublish(request.Subtypes, inserts),
            AttributeRules = ResolveAttributeRulesForPublish(request.AttributeRules, inserts),
            Symbology3D = symbology,
            Extrusion = extrusion
        };
    }

    private async Task<MetadataV2GraphMutation?> RewritePublishedLayerGraphAsync(
        int layerId,
        LayerPublishRequest request,
        IReadOnlyList<MetadataV2Field> schemaFields,
        string primaryKey,
        string? geometryColumn,
        string? geometryType,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        var resource = FindPublishedResource(graph, layerId);
        if (resource is null)
        {
            if (request.ImportTarget is not null)
                throw new LayerPublishingException(LayerPublishingErrorKind.Conflict, "The planned import publication is no longer available.");
            return null;
        }
        PublishedImportTarget.RequireReplacement(graph, resource.Metadata.Id, request,
            LayerPublicationNamespace.ResolveTenant(request.Namespace, _tenantContext?.TenantId));

        var now = DateTimeOffset.UtcNow;
        var updatedResource = ApplyReplacementFieldMetadata(
            resource,
            schemaFields,
            request,
            primaryKey,
            geometryColumn,
            geometryType,
            now);
        var updatedGraph = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = now,
            Resources = UpsertById(graph.Resources, updatedResource, static item => item.Metadata.Id)
        };
        var validation = MetadataV2GraphValidator.Validate(updatedGraph);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException(
                "Replaced layer field metadata is invalid: " + string.Join("; ", validation.Errors));
        }

        return await PersistMetadataV2MutationAsync(
                new MetadataV2GraphChange(graph, updatedGraph, expectedEtag),
                sharedMetadataTransaction,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static MetadataV2Object? FindPublishedResource(MetadataV2Graph graph, int layerId)
    {
        var binding = graph.StorageBindings.FirstOrDefault(candidate => candidate.StorageLayerId == layerId);
        if (binding is not null)
        {
            var bound = graph.Resources.FirstOrDefault(resource =>
                string.Equals(resource.Metadata.Id, binding.ResourceId, StringComparison.Ordinal));
            if (bound is not null)
            {
                return bound;
            }
        }

        var resourceId = BuildResourceId(layerId);
        return graph.Resources.FirstOrDefault(resource =>
            string.Equals(resource.Metadata.Id, resourceId, StringComparison.Ordinal));
    }

    private async Task ReplaceLayerFieldRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int layerId,
        List<LayerFieldInsert> fields,
        CancellationToken cancellationToken)
    {
        await using (var delete = new NpgsqlCommand(
            $"DELETE FROM {LayerFieldsTable} WHERE layer_id = @layerId",
            connection,
            transaction))
        {
            delete.Parameters.AddWithValue("@layerId", layerId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertFieldsAsync(connection, transaction, layerId, fields, cancellationToken).ConfigureAwait(false);
    }

    private async Task<LayerFieldRewriteTarget?> ReadLayerFieldRewriteTargetAsync(
        string connectionString,
        int layerId,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT
                layer_id,
                layer_name,
                description,
                table_schema,
                table_name,
                primary_key_column,
                geometry_type,
                srid,
                enabled,
                COALESCE(storage_options ->> 'managedStore', 'false') = 'true' AS managed_store
            FROM {LayersTable}
            WHERE layer_id = @layerId;
            """;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@layerId", layerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.GetBoolean(9))
        {
            return null;
        }

        return new LayerFieldRewriteTarget(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            reader.GetInt32(7),
            reader.GetBoolean(8));
    }

    // Null when the layer has no exact fields; otherwise the fields it kept as DateTime.
    private async Task<string[]?> ReadExactLayerDateTimeFieldsAsync(
        string connectionString,
        int layerId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(BuildRewriteFieldTypePolicySql(LayerFieldsTable), connection);
        command.Parameters.AddWithValue("@layerId", layerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0) && reader.GetBoolean(0)
            ? reader.GetFieldValue<string[]>(1)
            : null;
    }

    internal const string RewriteFieldTypePolicySql = """
        SELECT
            bool_or(field_type IN ('Decimal', 'TimestampOffset')),
            COALESCE(array_agg(field_name::text) FILTER (WHERE field_type = 'DateTime'), ARRAY[]::text[])
        FROM honua.layer_fields
        WHERE layer_id = @layerId;
        """;

    private static string BuildRewriteFieldTypePolicySql(string layerFieldsTable) => $"""
        SELECT
            bool_or(field_type IN ('Decimal', 'TimestampOffset')),
            COALESCE(array_agg(field_name::text) FILTER (WHERE field_type = 'DateTime'), ARRAY[]::text[])
        FROM {layerFieldsTable}
        WHERE layer_id = @layerId;
        """;

    private static string? ResolveReplacementGlobalId(
        IReadOnlyList<MetadataV2Field> fields,
        string? requested,
        string? previous)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var match = fields.FirstOrDefault(field =>
                field.Name.Equals(requested, StringComparison.OrdinalIgnoreCase)
                && field.Type == MetadataV2FieldType.Uuid);
            return match?.Name;
        }

        if (string.IsNullOrWhiteSpace(previous))
        {
            return null;
        }

        var existing = fields.FirstOrDefault(field =>
            field.Name.Equals(previous, StringComparison.OrdinalIgnoreCase)
            && field.Type == MetadataV2FieldType.Uuid);
        return existing?.Name;
    }

    private static string? KeepDeclaredField(HashSet<string> declared, string? fieldName)
        => fieldName is not null && declared.Contains(fieldName) ? fieldName : null;

    private static string? KeepTemporalField(IReadOnlyList<MetadataV2Field> fields, string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return null;
        }

        var field = fields.FirstOrDefault(candidate =>
            candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
        return field?.Type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.Time
                or MetadataV2FieldType.TimestampOffset
            ? field.Name
            : null;
    }

    private sealed record LayerFieldRewriteTarget(
        int LayerId,
        string LayerName,
        string? Description,
        string Schema,
        string Table,
        string? PrimaryKey,
        string GeometryType,
        int Srid,
        bool Enabled);
}
