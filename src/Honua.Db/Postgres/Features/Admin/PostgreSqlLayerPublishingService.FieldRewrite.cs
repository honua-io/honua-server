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

        await using var databases = await OpenPublicationDatabasesAsync(connectionString, request.ConnectionId, cancellationToken)
            .ConfigureAwait(false);
        var layer = await ReadLayerFieldRewriteTargetAsync(databases, layerId, cancellationToken)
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
                databases.Source,
                new PostGisTableLookup { Schema = request.Schema, Table = request.Table, GeometryColumn = request.GeometryColumn },
                cancellationToken)
            .ConfigureAwait(false)
            ?? throw new LayerPublishingException(
                LayerPublishingErrorKind.NotFound,
                $"Table '{request.Schema}.{request.Table}' was not found.");

        var geometryColumn = CanonicalizeGeometryColumn(request.GeometryColumn, tableInfo);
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

        var exactLayerDateTimeFields = await ReadExactLayerDateTimeFieldsAsync(databases.Catalog, layerId, cancellationToken)
            .ConfigureAwait(false);
        var geometryField = PublishedGeometryField.ForSource(geometryColumn, tableInfo);
        var fields = WithPublishableFieldNames(
            WithExactFieldTypes(
                BuildLayerFields(selectedColumns, primaryKeyColumn, geometryField, request.FieldDomains),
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

        var connection = databases.Catalog;
        var sourceGeometry = new SourceGeometryColumn
        {
            Connection = databases.Source,
            Schema = request.Schema,
            Table = request.Table,
            Column = geometryColumn,
        };
        await ApplySourceDimensionsAsync(request, sourceGeometry, cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var settings = await ReadFieldSettingsAsync(transaction, layerId, cancellationToken).ConfigureAwait(false);
        await ReplaceLayerFieldRowsAsync(connection, transaction, layerId, fields, cancellationToken)
            .ConfigureAwait(false);
        var resolvedSrid = ResolveRewrittenSrid(layer, request, tableInfo);
        layer = layer with { GeometryType = RewrittenGeometryType(geometryColumn, geometryType) ?? layer.GeometryType, Srid = resolvedSrid };
        await StoreGeometryTypeAsync(transaction, layer, cancellationToken).ConfigureAwait(false);
        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var carried = settings.CarryToRebuilt(settings.StoredFields, schemaFields);
        var rewriteTarget = new ReplacementGraphInput
        {
            LayerId = layerId,
            Request = request,
            RebuildFields = published => (carried = settings.CarryToRebuilt(published, schemaFields)).Fields,
            PrimaryKey = primaryKeyColumn.Name,
            GeometryColumn = geometryColumn,
            GeometryType = geometryType,
            ResolvedSrid = !string.IsNullOrWhiteSpace(geometryColumn) && resolvedSrid > 0 ? resolvedSrid : null
        };
        var mutation = await RetryMetadataGraphConflictAsync(() => RewritePublishedLayerGraphAsync(
                rewriteTarget,
                sharedMetadataTransaction,
                cancellationToken))
            .ConfigureAwait(false);
        await SaveFieldSettingsAsync(FieldRowsOf(transaction, layerId), carried, cancellationToken).ConfigureAwait(false);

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
            ServiceName = NormalizeServiceName(request.ServiceName),
            Warnings = carried.Warnings.Count > 0 ? carried.Warnings : null
        };
    }

    private static int ResolveRewrittenSrid(LayerFieldRewriteTarget layer, LayerPublishRequest request, TableInfo tableInfo)
        => string.IsNullOrWhiteSpace(CanonicalizeGeometryColumn(request.GeometryColumn, tableInfo))
            ? layer.Srid
            : request.Srid is > 0 ? request.Srid.Value
            : tableInfo.Srid is > 0 ? tableInfo.Srid.Value
            : layer.Srid;

    // Null when the source does not say.
    private static string? RewrittenGeometryType(string? geometryColumn, string? geometryType)
        => string.IsNullOrWhiteSpace(geometryColumn) ? "None"
            : string.IsNullOrWhiteSpace(geometryType) ? null
            : NormalizeGeometryType(geometryType);

    private async Task StoreGeometryTypeAsync(
        NpgsqlTransaction transaction, LayerFieldRewriteTarget layer, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {LayersTable} SET geometry_type = @geometryType, srid = @srid WHERE layer_id = @layerId", transaction.Connection, transaction);
        command.Parameters.AddWithValue("@geometryType", layer.GeometryType);
        command.Parameters.AddWithValue("@srid", layer.Srid);
        command.Parameters.AddWithValue("@layerId", layer.LayerId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
            {
                SourceColumn = field.SourceColumn,
                Precision = field.Precision,
                Scale = field.Scale,
                SqlType = field.SqlType
            })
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
            var update = new ReplacementSpatialUpdate
            {
                GeometryColumn = geometryColumn,
                GeometryType = geometryType,
                Srid = request.Srid,
                StorageCrsCoordinateEpoch = request.StorageCrsCoordinateEpoch
            };
            spatial = ApplyReplacementSpatial(spatial, update);
        }

        var previousEditing = resource.Editing;
        var globalId = ResolveReplacementGlobalId(schemaFields, request.GlobalIdField, previousEditing?.GlobalIdField);
        var hasEditorTracking = request.EditorTracking is { HasAny: true };
        var resolvedTracking = hasEditorTracking
            ? ResolvePublishedEditorTracking(request.EditorTracking, inserts)
            : null;
        MetadataV2ObjectEditing? editing = previousEditing is null && globalId is null && !request.SupportsAttachments && !hasEditorTracking
            ? null
            : (previousEditing ?? new MetadataV2ObjectEditing { CanModify = false, SupportsRelatedRecords = false }) with
            {
                GlobalIdField = globalId,
                SupportsAttachments = request.SupportsAttachments || previousEditing?.SupportsAttachments == true,
                CreatorField = resolvedTracking?.CreatorField ?? KeepTypedField(schemaFields, previousEditing?.CreatorField, EditorTrackingUserFieldTypes),
                CreatedAtField = resolvedTracking?.CreatedAtField ?? KeepTypedField(schemaFields, previousEditing?.CreatedAtField, EditorTrackingTimeFieldTypes),
                EditorField = resolvedTracking?.EditorField ?? KeepTypedField(schemaFields, previousEditing?.EditorField, EditorTrackingUserFieldTypes),
                UpdatedAtField = resolvedTracking?.UpdatedAtField ?? KeepTypedField(schemaFields, previousEditing?.UpdatedAtField, EditorTrackingTimeFieldTypes)
            };

        return resource with
        {
            Metadata = resource.Metadata with { UpdatedAt = now },
            TypeValue = datasetKind,
            SchemaFields = schemaFields,
            Spatial = spatial,
            Temporal = ReconcileTemporal(resource.Temporal, schemaFields),
            Display = display,
            Editing = editing,
            Subtypes = ResolveSubtypesForPublish(request.Subtypes, inserts),
            AttributeRules = ResolveAttributeRulesForPublish(request.AttributeRules, inserts),
            Symbology3D = ReconcileSymbology(resource.Symbology3D, declared),
            Extrusion = ReconcileExtrusion(resource.Extrusion, schemaFields)
        };
    }

    private readonly record struct ReplacementSpatialUpdate
    {
        public required string GeometryColumn { get; init; }
        public string? GeometryType { get; init; }
        public int? Srid { get; init; }
        public double? StorageCrsCoordinateEpoch { get; init; }
    }

    private static MetadataV2ObjectSpatial ApplyReplacementSpatial(
        MetadataV2ObjectSpatial spatial,
        ReplacementSpatialUpdate update)
    {
        var geometryKind = !string.IsNullOrWhiteSpace(update.GeometryType)
            ? MapMetadataV2GeometryType(NormalizeGeometryType(update.GeometryType))
            : spatial.GeometryTypeValue;
        var updated = spatial with
        {
            PrimaryGeometryField = update.GeometryColumn,
            GeometryTypeValue = geometryKind
        };
        if (update.Srid is not > 0)
        {
            return updated;
        }

        var srid = update.Srid.Value;
        var spatialRef = CreateSpatialReference(srid);
        return updated with
        {
            SpatialReference = updated.SpatialReference?.Srid == srid ? updated.SpatialReference : spatialRef,
            StorageCrs = updated.StorageCrs?.Srid == srid ? updated.StorageCrs : spatialRef,
            StorageCrsCoordinateEpoch = updated.StorageCrs?.Srid == srid
                ? update.StorageCrsCoordinateEpoch ?? updated.StorageCrsCoordinateEpoch
                : update.StorageCrsCoordinateEpoch
        };
    }

    private readonly record struct ReplacementGraphInput
    {
        public required int LayerId { get; init; }
        public required LayerPublishRequest Request { get; init; }
        public required Func<IReadOnlyList<MetadataV2Field>, IReadOnlyList<MetadataV2Field>> RebuildFields { get; init; }
        public required string PrimaryKey { get; init; }
        public string? GeometryColumn { get; init; }
        public string? GeometryType { get; init; }
        public int? ResolvedSrid { get; init; }
    }

    private async Task<MetadataV2GraphMutation?> RewritePublishedLayerGraphAsync(
        ReplacementGraphInput input,
        NpgsqlTransaction? sharedMetadataTransaction,
        CancellationToken cancellationToken)
    {
        var (graph, expectedEtag) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        var resource = FindPublishedResource(graph, input.LayerId, new LayerStorageScope(input.Request.ConnectionId));
        if (resource is null)
        {
            if (input.Request.ImportTarget is not null)
                throw new LayerPublishingException(LayerPublishingErrorKind.Conflict, "The planned import publication is no longer available.");
            return null;
        }
        PublishedImportTarget.RequireReplacement(graph, resource.Metadata.Id, input.Request,
            LayerPublicationNamespace.ResolveTenant(input.Request.Namespace, _tenantContext?.TenantId));

        var now = DateTimeOffset.UtcNow;
        var updatedResource = ApplyReplacementFieldMetadata(
            resource,
            input.RebuildFields(resource.SchemaFields),
            input.Request,
            input.PrimaryKey,
            input.GeometryColumn,
            input.GeometryType,
            now);
        if (updatedResource.Spatial is { } spatial && input.ResolvedSrid is > 0 && !string.IsNullOrWhiteSpace(input.GeometryColumn))
        {
            var spatialUpdate = new ReplacementSpatialUpdate
            {
                GeometryColumn = input.GeometryColumn,
                GeometryType = input.GeometryType,
                Srid = input.ResolvedSrid,
                StorageCrsCoordinateEpoch = input.Request.StorageCrsCoordinateEpoch
            };
            updatedResource = updatedResource with { Spatial = ApplyReplacementSpatial(spatial, spatialUpdate) };
        }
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

    internal static MetadataV2Object? FindPublishedResource(
        MetadataV2Graph graph,
        int layerId,
        LayerStorageScope? storageScope = null)
    {
        // An image resource can share the layer's storage id; it publishes no fields.
        var boundIds = graph.StorageBindings
            .Where(candidate => candidate.StorageLayerId == layerId
                && (storageScope is null || BindingMatchesStorageScope(candidate, storageScope)))
            .Select(static candidate => candidate.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        var bound = graph.Resources
            .Where(resource => boundIds.Contains(resource.Metadata.Id))
            .MaxBy(static resource => resource.SchemaFields.Count);
        if (bound is not null)
        {
            return bound;
        }

        var resourceId = BuildLayerGraphId("res-layer", layerId, storageScope?.ConnectionId);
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
        PublicationDatabases databases,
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
            WHERE layer_id = @layerId
              AND source_connection_id IS NOT DISTINCT FROM @sourceConnectionId;
            """;

        await using var command = new NpgsqlCommand(sql, databases.Catalog);
        command.Parameters.AddWithValue("@layerId", layerId);
        AddSourceConnectionParameter(command, databases.ForeignConnectionId);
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
        NpgsqlConnection connection,
        int layerId,
        CancellationToken cancellationToken)
    {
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
