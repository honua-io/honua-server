// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Main partial: class declaration, DI surface, public ILayerPublishingService methods,
// shared constants/fields, the LoggerMessage Log class, and the nested DTO records
// (LayerFieldInsert, LayerExtentInsert, LayerExtentRefreshMetadata, GeometryHealth,
// ResolvedPublishValidation) used across partials. Implementation helpers live in:
//   * PostgreSqlLayerPublishingService.MetadataV2Graph.cs   â€” V2 graph projection
//   * PostgreSqlLayerPublishingService.Validation.cs        â€” publish validation pipeline
//   * PostgreSqlLayerPublishingService.TableIntrospection.cs â€” source-table discovery
//   * PostgreSqlLayerPublishingService.LayerPersistence.cs  â€” honua.* catalog writes
//   * PostgreSqlLayerPublishingService.ExtentRefresh.cs     â€” extent recomputation SQL
//   * PostgreSqlLayerPublishingService.SqlHelpers.cs        â€” shared quoting / expression helpers

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService(
    ITableDiscoveryService tableDiscoveryService,
    IMetadataV2GraphStore metadataGraphStore,
    ILogger<PostgreSqlLayerPublishingService> logger,
    string? metadataSchema = null,
    Honua.Core.Features.Styling.Abstractions.IStyleCatalog? styleCatalog = null,
    Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider? featureStoreConnections = null,
    LayerPublishingOptions? publishingOptions = null,
    Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext? tenantContext = null,
    PostgresSchemaConfiguration? schemaConfiguration = null,
    Honua.Core.Features.Infrastructure.Abstractions.ISchemaContext? schemaContext = null,
    Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>? sessionLockConnections = null) : ILayerPublishingService
{
    private const string DefaultServiceName = "default";
    private const int CatalogExtentSrid = 4326;
    private const string SourceBackedStorageOptionsJson = """{"sourceBacked":"true"}""";
    private const string SeverityPass = "pass";
    private const string SeverityWarning = "warning";
    private const string SeverityError = "error";
    private const string LayerConflictCheckCode = "layer-conflict";
    private const string SourceIntegerPrimaryKeyObjectIdStrategy = "source-integer-primary-key";
    private const string UnsupportedSourcePrimaryKeyObjectIdStrategy = "unsupported-source-primary-key";
    private const string UnresolvedObjectIdStrategy = "unresolved";
    private const int MaxJsonbBuildObjectPairs = 50;
    private static readonly string[] _defaultFormats = ["JSON", "GeoJSON"];
    private static readonly string[] _defaultCapabilities = ["Query", "Extract"];
    private static readonly string[] _editableCapabilities = ["Query", "Extract", "Create", "Update", "Delete"];
    private const string ManagedSourceIdField = "honua_source_id";
    private readonly Honua.Core.Features.Infrastructure.Abstractions.IAdoNetDatabaseConnectionProvider? _managedConnectionProvider = featureStoreConnections;

    private readonly ITableDiscoveryService _tableDiscoveryService = tableDiscoveryService;
    private readonly PostgresSchemaConfiguration _schemaConfiguration = schemaConfiguration ?? new(
        metadataSchema ?? PostgresSchemaConfiguration.DefaultMetadataSchema,
        PostgresSchemaConfiguration.DefaultDataSchema,
        [PostgresSchemaConfiguration.DefaultDataSchema, "public"]);
    private string MetadataSchemaName => _schemaConfiguration.MetadataSchema;
    internal PostgresSchemaConfiguration SchemaConfiguration => _schemaConfiguration;
    internal string LayersTable => SchemaSearchPath.QualifyTable("layers", MetadataSchemaName);
    private string LayersSequence => SchemaSearchPath.QualifyTable("layers_layer_id_seq", MetadataSchemaName);
    private string LayerFieldsTable => SchemaSearchPath.QualifyTable("layer_fields", MetadataSchemaName);
    private string ServicesTable => SchemaSearchPath.QualifyTable("services", MetadataSchemaName);
    private string ServiceLayersTable => SchemaSearchPath.QualifyTable("service_layers", MetadataSchemaName);
    // Secure connections always live in the honua schema regardless of Database:Schema (migration 006).
    internal string DataConnectionsTable => SchemaSearchPath.QualifyTable(
        "data_connections",
        PostgresSchemaConfiguration.DefaultMetadataSchema);
    private readonly Honua.Core.Features.Infrastructure.Abstractions.ISchemaContext? _schemaContext = schemaContext;
    private readonly IMetadataV2GraphStore _metadataGraphStore = metadataGraphStore;
    private readonly Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext? _tenantContext = tenantContext;

    // The publish path loads the current graph as the base it mutates and saves. It must
    // read only the genuinely-activated snapshot, never the V1-catalog compat synthesis
    // that GetCurrentAsync performs for serving paths: a synthesized
    // base is never persisted, so SaveAsync's reconciliation against metadata_v2_current
    // fails and every AutoPublish import reports "publishing did not complete". The
    // Postgres store implements this seam; a non-implementing test double falls back to
    // the legacy throw-on-missing GetCurrentAsync behavior below.
    private readonly Features.Metadata.IMetadataV2GraphWriteBaseReader? _metadataWriteBaseReader =
        metadataGraphStore as Features.Metadata.IMetadataV2GraphWriteBaseReader;
    private readonly Features.Metadata.ITransactionalMetadataV2GraphStore? _transactionalMetadataGraphStore =
        metadataGraphStore as Features.Metadata.ITransactionalMetadataV2GraphStore;
    private readonly ILogger<PostgreSqlLayerPublishingService> _logger = logger;
    private readonly int _materializationTimeoutSeconds =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedMaterializationTimeoutSeconds();
    private readonly int _materializationBatchSize =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedMaterializationBatchSize();
    private readonly int _inlineFeatureDeleteLimit =
        (publishingOptions ?? new LayerPublishingOptions()).GetValidatedInlineFeatureDeleteLimit();
    private readonly Honua.Core.Features.Styling.Abstractions.IStyleCatalog? _styleCatalog = styleCatalog;

    // The Honua-managed metadata schema that owns the shared `features` table
    // (default 'honua', overridable via Database:Schema). Only a `features` table in
    // THIS schema is the shared multi-layer table whose rows carry the JSONB
    // `attributes` column and the `layer_id` discriminator; a user source table that
    // merely happens to be named `features` in another schema (e.g. public.features)
    // must NOT be treated as the shared table.
    private readonly string _metadataSchema = string.IsNullOrWhiteSpace(metadataSchema)
        ? "honua"
        : metadataSchema.Trim();

    // The schema the managed feature writer qualifies the shared `features` table with.
    // A managed-store binding must name exactly the table that writer writes.
    private readonly string? _configuredMetadataSchema = metadataSchema;
    private string ConfiguredFeatureSchema => PostgresSchemaConfiguration.ResolveFeatureStoreSchema(
        _schemaContext?.CurrentSchema ?? _configuredMetadataSchema);

    // Resolved through the server's own feature-store connections (the ones the managed feature
    // writer uses): proves a managed-store publish reaches the table that writer writes, and keeps
    // that table out of source publication.
    private readonly ServerFeatureTable? _serverFeatureTable = featureStoreConnections is null
        ? null
        : new ServerFeatureTable(featureStoreConnections, schemaContext?.CurrentSchema ?? metadataSchema);

    public Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
        string connectionString,
        string serviceName,
        CancellationToken cancellationToken = default)
        => ListPublishedLayersAsync(connectionString, serviceName, null, cancellationToken);

    public async Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
        string connectionString,
        string serviceName,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var normalizedService = NormalizeServiceName(serviceName);
        await ValidateTenantAccessAsync(normalizedService, null, null, cancellationToken).ConfigureAwait(false);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var layers = await ReadPublishedLayersAsync(
                new PublishedLayerReadScope(connection, null,
                    new ConnectionLayerScope(normalizedService, connectionId, ManagedDataConnection.Id)),
                cancellationToken)
            .ConfigureAwait(false);
        return await ApplyListedLayerScopeAsync(
            new ListedLayerScope(connection, normalizedService, layers, connectionId),
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct ListedLayerScope(
        NpgsqlConnection Connection,
        string NormalizedService,
        List<PublishedLayerSummary> Layers,
        Guid? ConnectionId);

    private async Task<IReadOnlyList<PublishedLayerSummary>> ApplyListedLayerScopeAsync(
        ListedLayerScope scope,
        CancellationToken cancellationToken)
    {
        var layerIds = scope.Layers.Select(layer => layer.StorageLayerId).ToHashSet();
        var storageScope = await ResolveLayerStorageScopeAsync(
            scope.Connection, null, layerIds, scope.ConnectionId, cancellationToken).ConfigureAwait(false);
        await ValidateTenantAccessAsync(
            scope.NormalizedService, layerIds, storageScope, cancellationToken).ConfigureAwait(false);
        return await HydrateSourceGovernanceAsync(
            scope.Layers, scope.NormalizedService, storageScope, cancellationToken).ConfigureAwait(false);
    }

    private const string PublishedLayerColumns = """
        l.layer_id,
        l.layer_name,
        l.description,
        l.table_schema,
        l.table_name,
        l.primary_key_column,
        l.geometry_type,
        l.srid,
        l.enabled
        """;

    // honua.layers.extent is GEOMETRY(POLYGON, 4326); layer_id is the key, so the extent needs no GROUP BY entry.
    private const string PublishedLayerSelect = PublishedLayerColumns + """
        ,
        COUNT(f.field_name)::int AS field_count,
        ST_XMin(l.extent) AS extent_min_x,
        ST_YMin(l.extent) AS extent_min_y,
        ST_XMax(l.extent) AS extent_max_x,
        ST_YMax(l.extent) AS extent_max_y
        """;

    private readonly record struct PublishedLayerReadScope(
        NpgsqlConnection Connection, NpgsqlTransaction? Transaction, ConnectionLayerScope Ownership);

    private async Task<List<PublishedLayerSummary>> ReadPublishedLayersAsync(
        PublishedLayerReadScope scope,
        CancellationToken cancellationToken)
    {
        var normalizedService = scope.Ownership.ServiceName;
        var layers = new List<PublishedLayerSummary>();
        var sql = $"""
            SELECT
                {PublishedLayerSelect}
            FROM {LayersTable} l
            INNER JOIN {ServiceLayersTable} sl
                ON sl.layer_id = l.layer_id
            LEFT JOIN {LayerFieldsTable} f
                ON f.layer_id = l.layer_id
            WHERE sl.service_name = @serviceName
              AND {PublishedLayerConnectionPredicate}
            GROUP BY
                {PublishedLayerColumns}
            ORDER BY l.layer_id;
            """;

        await using var command = new NpgsqlCommand(sql, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("@serviceName", normalizedService);
        await AddPublishedLayerConnectionParametersAsync(
            command, scope.Ownership, cancellationToken).ConfigureAwait(false);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            layers.Add(ReadPublishedLayer(reader, normalizedService));
        }

        return layers;
    }

    private static PublishedLayerSummary ReadPublishedLayer(NpgsqlDataReader reader, string serviceName)
        => new()
        {
            StorageLayerId = reader.GetInt32(0),
            LayerName = reader.GetString(1),
            Description = reader.IsDBNull(2) ? null : reader.GetString(2),
            Schema = reader.GetString(3),
            Table = reader.GetString(4),
            PrimaryKey = reader.IsDBNull(5) ? null : reader.GetString(5),
            GeometryType = reader.GetString(6),
            Srid = reader.GetInt32(7),
            Enabled = reader.GetBoolean(8),
            FieldCount = reader.GetInt32(9),
            ServiceName = serviceName,
            Extent = ReadPublishedLayerExtent(reader),
        };

    private static PublishedLayerExtent? ReadPublishedLayerExtent(NpgsqlDataReader reader)
        => reader.IsDBNull(10)
            ? null
            : new PublishedLayerExtent
            {
                MinX = reader.GetDouble(10),
                MinY = reader.GetDouble(11),
                MaxX = reader.GetDouble(12),
                MaxY = reader.GetDouble(13),
            };

    public async Task<PublishedLayerSummary> PublishLayerAsync(
        string connectionString,
        LayerPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        using var pinnedSchema = OpenCommittedSchemaScope(
            connectionString, request.ConnectionEndpointFingerprint,
            request.CommittedSinkPublication, request.Schema, request.Table);

        var schema = request.Schema?.Trim();
        var table = request.Table?.Trim();
        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema and table are required.");
        }

        if (string.IsNullOrWhiteSpace(request.LayerName))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Layer name is required.");
        }

        if (request.ServiceLayerIndex is < 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "serviceLayerIndex must be zero or greater.");
        }

        if (!LayerPublishSourceMetadataBounds.TryValidate(request, out var sourceMetadataError))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, sourceMetadataError!);
        }

        if (!IsSafeIdentifier(schema) || !IsSafeIdentifier(table))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Schema or table contains invalid characters.");
        }

        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                CommittedSinkSchemaGate.RefusalMessage(_schemaConfiguration, schema, table));
        }

        var serviceName = NormalizeServiceName(request.ServiceName);
        var publicationScope = ResolvePublicationScope(request.Namespace, _tenantContext?.TenantId);
        var (scopeGraph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        ValidatePublicationScope(scopeGraph, serviceName, publicationScope);
        PublishedServiceOrganization.RequirePublicNameForNewService(scopeGraph, serviceName, request);
        var isManagedStore = request.StorageMode == LayerStorageMode.Managed || request.CreateEditableCopy;
        var publicationCapabilities = ResolvePublicationCapabilities(
            request.Capabilities ?? (request.CreateEditableCopy ? _editableCapabilities : null), isManagedStore);

        var managedCopyTarget = request.CreateEditableCopy
            ? await ReadManagedCopyTargetAsync(cancellationToken).ConfigureAwait(false)
            : null;
        var managedStoreIdentity = isManagedStore
            ? await CaptureManagedStoreIdentityAsync(cancellationToken).ConfigureAwait(false)
            : null;
        // This connection holds the importer session lock below. On Lambda it is unpooled, so
        // closing it ends the RDS Proxy-pinned session.
        var publishConnectionString = (sessionLockConnections?.Value ?? PostgresSessionLockConnections.Pooled).Resolve(connectionString);
        await using var connection = new NpgsqlConnection(publishConnectionString);
        await connection.OpenAsync(cancellationToken);
        // Keep the connection string's search_path. The request schema is not this
        // database's search path: overwriting it makes to_regclass('features') resolve
        // the server's store, so a foreign connection looks local and a source snapshot
        // lands in the wrong features table.
        // Wait for any importer before discovery or the repeatable-read snapshot exists.
        await using var importSourceLock = await ImportedDatasetSpatialMetadata.AcquireSessionLockAsync(
            connection, schema, table, cancellationToken);

        var validation = await ValidateTableForPublishCoreAsync(
                connectionString,
                new TablePublishValidationRequest
                {
                    AllowEmptyTable = request.AllowEmptyTable,
                    ManagedStore = isManagedStore,
                    ExactTypes = request.ExactTypes,
                    TemporalColumn = request.TemporalColumn,
                    Schema = schema,
                    Table = table,
                    LayerName = request.LayerName,
                    ServiceName = serviceName,
                    TargetSrid = request.Srid,
                    GeometryColumn = request.GeometryColumn,
                    GeometryType = request.GeometryType,
                    PrimaryKey = request.PrimaryKey,
                    Fields = request.Fields,
                    ConnectionEndpointFingerprint = request.ConnectionEndpointFingerprint,
                    CommittedSinkPublication = request.CommittedSinkPublication
                },
                cancellationToken,
                connection)
            .ConfigureAwait(false);
        ThrowIfPublishValidationFailed(validation, request.CreateEditableCopy);

        var sourceLookup = new PostGisTableLookup { Schema = schema, Table = table, GeometryColumn = request.GeometryColumn };
        var tableInfo = await ResolveTableInfoForValidationAsync(connection, sourceLookup, cancellationToken)
            ?? throw new LayerPublishingException(
                LayerPublishingErrorKind.NotFound,
                $"Table '{schema}.{table}' was not found.");

        var geometryColumn = string.IsNullOrWhiteSpace(request.GeometryColumn)
            ? tableInfo.GeometryColumn
            : request.GeometryColumn;

        if (string.IsNullOrWhiteSpace(geometryColumn) &&
            (!string.IsNullOrWhiteSpace(request.GeometryType) || request.HasZ || request.HasM))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "An attribute-only table cannot declare geometry type or dimensions.");
        }

        var requestedOrInferredGeometryType = !string.IsNullOrWhiteSpace(request.GeometryType)
            ? request.GeometryType
            : IsGenericGeometryColumn(tableInfo.GeometryType)
                ? validation.GeometryType
                : null;
        var geometryTypeRaw = string.IsNullOrWhiteSpace(requestedOrInferredGeometryType)
            ? tableInfo.GeometryType
            : requestedOrInferredGeometryType;

        if (!string.IsNullOrWhiteSpace(geometryColumn) && string.IsNullOrWhiteSpace(geometryTypeRaw))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Geometry type is required.");
        }

        var geometryType = string.IsNullOrWhiteSpace(geometryColumn) ? "None" : NormalizeGeometryType(geometryTypeRaw!);
        var sourceGeometry = new SourceGeometryColumn
        {
            Connection = connection,
            Schema = schema,
            Table = table,
            Column = geometryColumn,
            IsManagedStore = isManagedStore
        };
        await ApplySourceDimensionsAsync(request, sourceGeometry, cancellationToken).ConfigureAwait(false);

        // A legacy client may request the single-part spelling for a source that
        // is physically constrained to its multi family. Publish the stored type.
        var sourceType = tableInfo.GeometryType?.ToUpperInvariant();
        geometryType = (geometryType, sourceType) switch
        {
            ("Point", "MULTIPOINT") => "MultiPoint",
            ("LineString", "MULTILINESTRING") => "MultiLineString",
            ("Polygon", "MULTIPOLYGON") => "MultiPolygon",
            _ => geometryType
        };
        geometryType = isManagedStore ? ManagedCopyGeometryType(geometryType) : geometryType;

        var serviceSrid = await ResolveExistingServiceSridAsync(connection, serviceName, cancellationToken)
            .ConfigureAwait(false);
        var sourceSrid = validation.SourceSrid is > 0 ? validation.SourceSrid : null;
        var srid = serviceSrid ?? request.Srid ?? sourceSrid ?? 4326;
        if (srid <= 0)
        {
            srid = 4326;
        }
        var storageSrid = sourceSrid ?? srid;

        var columns = tableInfo.Columns;
        if (columns.Count == 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "No columns available for publishing.");
        }

        var selectedColumns = ResolveSelectedColumns(columns, request.Fields);
        if (selectedColumns.Count == 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "No fields selected for publishing.");
        }

        var primaryKeyName = ResolvePrimaryKeyName(selectedColumns, request.PrimaryKey);
        if (primaryKeyName is null && (!isManagedStore || request.CreateEditableCopy))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Primary key is required.");
        }

        var primaryKeyColumn = primaryKeyName is null
            ? null
            : selectedColumns.FirstOrDefault(col =>
                string.Equals(col.Name, primaryKeyName, StringComparison.OrdinalIgnoreCase));
        if (primaryKeyColumn == null && (!isManagedStore || request.CreateEditableCopy))
        {
            var existsInTable = columns.Any(col =>
                string.Equals(col.Name, primaryKeyName, StringComparison.OrdinalIgnoreCase));
            var message = existsInTable
                ? $"Primary key field '{primaryKeyName}' must be included in selected fields."
                : $"Primary key field '{primaryKeyName}' was not found on the source table.";
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, message);
        }

        // A managed-store layer takes its identity from the managed store, so its source key
        // may be of any type, unselected or absent.
        if (!isManagedStore || request.CreateEditableCopy)
        {
            var primaryKeyType = MapPostgresType(primaryKeyColumn!.DataType);
            if (primaryKeyType is not MetadataV2FieldType.Integer and not MetadataV2FieldType.BigInteger)
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    "Primary key must be an integer column.");
            }
        }

        var fields = WithExactFieldTypes(
            isManagedStore && !request.CreateEditableCopy
                ? BuildManagedLayerFields(selectedColumns, primaryKeyColumn, geometryColumn, request.FieldDomains)
                : BuildLayerFields(selectedColumns, primaryKeyColumn!, geometryColumn, request.FieldDomains),
            selectedColumns,
            PublishFieldTypePolicy.ForPublish(request, primaryKeyColumn?.Name));
        var publishedNames = !isManagedStore || request.CreateEditableCopy
            ? WithPublishableFieldNames(fields, primaryKeyColumn!.Name, ReservedNamesFor(request, primaryKeyColumn.Name))
            : null;
        fields = publishedNames?.Fields ?? fields;
        var snapshotAttributes = SnapshotAttributesFor(
            isManagedStore && !request.CreateEditableCopy
                ? SelectManagedAttributeColumns(selectedColumns, primaryKeyColumn, geometryColumn)
                : selectedColumns,
            fields);

        var managedSchema = request.CreateEditableCopy
            ? await ValidateManagedCopyTargetAsync(connection, managedCopyTarget!, cancellationToken).ConfigureAwait(false)
            : null;
        if (request.CreateEditableCopy)
        {
            var primaryIndex = fields.FindIndex(field => field.Name.Equals(primaryKeyColumn!.Name, StringComparison.OrdinalIgnoreCase));
            fields[primaryIndex] = fields[primaryIndex] with { Type = MetadataV2FieldType.BigInteger };
            fields.Add(new LayerFieldInsert(ManagedSourceIdField, MetadataV2FieldType.BigInteger, null, true,
                "Original source object ID for migration identity mapping; null for newly created features."));
        }

        // Reject a bad temporal column before any rows are copied; the graph projection resolves it again.
        _ = ResolveTemporalColumnForPublish(request.TemporalColumn, fields);

        // The rows are copied once, in their own repeatable-read transaction, under a reserved layer id that no catalog
        // row names yet, so no reader sees them. Only the short catalog transaction retries when another catalog change
        // commits meanwhile, and a publish that fails there removes the rows it copied.
        var sourceTable = table;
        var effectiveTable = sourceTable;
        var effectiveGeometryType = geometryType;
        PublishedLayerStorage storage;
        int layerId;
        double? storageCoordinateEpoch;
        LayerExtentInsert? extent;
        UnpublishedLayerRows? unpublishedRows = null;
        var copyCommitStarted = false;
        try
        {
            // Every physical-cursor page must observe the same source snapshot.
            await using (var copyTransaction = await connection.BeginTransactionAsync(
                System.Data.IsolationLevel.RepeatableRead, cancellationToken))
            {
                await RequireSourceSchemaUnchangedAsync(copyTransaction);

                if (!isManagedStore)
                {
                    await RequireUniqueSourceKeyInTransactionAsync(
                            copyTransaction, new SourceKeyCandidate(schema, effectiveTable, primaryKeyColumn!.Name), cancellationToken)
                        .ConfigureAwait(false);
                }

                // One type from a mixed or generic table publishes through its own view, so each type is its own layer.
                if (!isManagedStore && GeometryFamilyViewFor(validation, requestedOrInferredGeometryType) is { } familyView)
                {
                    (effectiveTable, effectiveGeometryType) = await PrepareGeometryFamilyViewAsync(copyTransaction, familyView, cancellationToken)
                        .ConfigureAwait(false);
                    await ApplySourceDimensionsAsync(request, sourceGeometry with { Table = effectiveTable }, cancellationToken).ConfigureAwait(false);
                }

                // Checked again under the publish lock when the catalog commits; here it only spares a needless copy.
                await RequireSourceTableUnpublishedAsync(copyTransaction);

                storage = isManagedStore
                    ? BuildManagedStoreStorage(
                        ConfiguredFeatureSchema,
                        srid,
                        (schema, effectiveTable))
                    : PublishedLayerStorage.ForSourceTable(schema, effectiveTable, primaryKeyColumn!.Name, geometryColumn, storageSrid,
                        SmallintFieldNames(selectedColumns, fields));

                storageCoordinateEpoch = await ResolveImportedStorageEpochAsync(
                    connection, copyTransaction, request, schema, sourceTable, geometryColumn, storageSrid,
                    storage.StorageSrid, cancellationToken);

                if (storage.IsManagedStore)
                {
                    await VerifyManagedStoreConnectionAsync(connection, copyTransaction, cancellationToken, managedStoreIdentity).ConfigureAwait(false);
                }

                extent = await ReadLayerExtentAsync(
                        connection,
                        copyTransaction,
                        schema,
                        effectiveTable,
                        geometryColumn,
                        storageSrid,
                        managedLayerId: null,
                        cancellationToken)
                    .ConfigureAwait(false);

                layerId = await ReserveLayerIdAsync(connection, copyTransaction, cancellationToken).ConfigureAwait(false);
                var globalIdIndex = ManagedGlobalIdIndexFor(storage, layerId, ResolveEditingForPublish(request, fields)?.GlobalIdField);
                unpublishedRows = new UnpublishedLayerRows
                {
                    ConnectionString = publishConnectionString,
                    LayerId = layerId,
                    ManagedFeaturesSchema = storage.IsManagedStore ? storage.Schema : null,
                    GlobalIdIndex = globalIdIndex,
                    GeometryFamilyView = effectiveTable == sourceTable ? null : (schema, effectiveTable),
                };
                await SerializeGlobalIdPublishAsync(copyTransaction, globalIdIndex, cancellationToken).ConfigureAwait(false);
                var materializedCount = await MaterializeLayerFeaturesAsync(
                    connection,
                    copyTransaction,
                    layerId,
                    schema,
                    effectiveTable,
                    geometryColumn,
                    srid,
                    snapshotAttributes,
                    storage.IsManagedStore ? storage.Schema : null,
                    cancellationToken);
                Log.LayerMaterialized(_logger, layerId, materializedCount);

                var managedRows = new ManagedLayerRows(storage.Schema, layerId, effectiveGeometryType);
                if (storage.IsManagedStore)
                {
                    await NormalizeManagedRowsToMultiAsync(copyTransaction, managedRows, cancellationToken).ConfigureAwait(false);
                }

                if (managedSchema is not null)
                {
                    await KeepManagedCopySourceIdentityAsync(
                        copyTransaction, managedRows with { FeaturesSchema = managedSchema }, primaryKeyColumn!.Name, cancellationToken)
                        .ConfigureAwait(false);
                }

                await BuildManagedGlobalIdIndexAsync(copyTransaction, globalIdIndex, cancellationToken).ConfigureAwait(false);
                copyCommitStarted = true;
                await FeatureDataAccess.CommitEditTransactionAsync(copyTransaction, cancellationToken).ConfigureAwait(false);
            }

            return await CommitPublicationCatalogAsync();
        }
        catch (Exception exception) when (copyCommitStarted && exception is not OutOfMemoryException)
        {
            // Runs once the copy transaction has ended, so removing its rows cannot wait on its locks. A copy commit
            // that failed in flight may still have stored them.
            await DiscardUnpublishedRowsAsync(unpublishedRows!).ConfigureAwait(false);
            if (exception is PostgresException postgresException && AntipodalEdgeRefusal.Matches(postgresException))
            {
                throw AntipodalEdgeRefusal.Create();
            }

            throw;
        }
        catch (PostgresException ex) when (AntipodalEdgeRefusal.Matches(ex))
        {
            throw AntipodalEdgeRefusal.Create();
        }

        async Task RequireSourceSchemaUnchangedAsync(NpgsqlTransaction transaction)
        {
            await ImportedDatasetSpatialMetadata.LockRelationAsync(connection, transaction, schema, sourceTable, cancellationToken);
            var protectedTable = await ResolveTableInfoForValidationAsync(
                connection, sourceLookup with { Table = sourceTable, Transaction = transaction }, cancellationToken);
            if (protectedTable is null || protectedTable.GeometryColumn != tableInfo.GeometryColumn ||
                protectedTable.GeometryType != tableInfo.GeometryType || protectedTable.Srid != tableInfo.Srid ||
                protectedTable.Columns.Count != columns.Count ||
                !protectedTable.Columns.Zip(columns).All(pair => pair.First.Name == pair.Second.Name &&
                    pair.First.DataType == pair.Second.DataType && pair.First.IsNullable == pair.Second.IsNullable &&
                    pair.First.IsPrimaryKey == pair.Second.IsPrimaryKey && pair.First.MaxLength == pair.Second.MaxLength))
            {
                throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                    "Source schema changed while preparing publication; retry against the current source.");
            }
        }

        // A managed-store layer is an independent copy of the source rows, so the one-layer-per-source-table rule that
        // protects source-backed layers does not apply to it.
        async Task RequireSourceTableUnpublishedAsync(NpgsqlTransaction transaction)
        {
            if (!isManagedStore &&
                await FindExistingLayerAsync(connection, transaction, schema, effectiveTable, cancellationToken) is { } existingLayerId)
            {
                throw LayerPublishingException.ForPublishedSourceTable($"{schema}.{effectiveTable}", existingLayerId);
            }
        }

        async Task<PublishedLayerSummary> CommitPublicationCatalogAsync()
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await CommitPublicationCatalogOnceAsync();
                }
                catch (MetadataV2GraphConcurrencyException) when (request.ExpectedMetadataRevision is not null)
                {
                    throw LayerPublicationBaseChanged.Create();
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure
                    && attempt < MetadataGraphConflictAttempts)
                {
                    // Any configuration write committed meanwhile can cause this, so a pinned publication
                    // retries too: the next attempt rechecks the pinned revision against a new snapshot.
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.SerializationFailure
                    && request.ExpectedMetadataRevision is not null)
                {
                    throw LayerPublicationBaseChanged.Create();
                }
                catch (MetadataV2GraphConcurrencyException) when (attempt < MetadataGraphConflictAttempts)
                {
                    // The catalog transaction rolled back cleanly; retry against the new snapshot.
                }
            }
        }

        async Task<PublishedLayerSummary> CommitPublicationCatalogOnceAsync()
        {
            await using var transaction = await connection.BeginTransactionAsync(
                System.Data.IsolationLevel.RepeatableRead, cancellationToken);
            await RequireSourceSchemaUnchangedAsync(transaction);
            await using var connectionLease = await AcquireConnectionPublishLeaseAsync(
                    transaction, request.ConnectionId, cancellationToken)
                .ConfigureAwait(false);
            var serviceCreated = await EnsureServiceAsync(connection, transaction, serviceName, srid, request.ConnectionId, cancellationToken);
            await AcquireLayerPublishLockAsync(connection, transaction, schema, effectiveTable, cancellationToken);
            await RequireSourceTableUnpublishedAsync(transaction);

            await InsertLayerAsync(
                connection,
                transaction,
                layerId,
                request.LayerName.Trim(),
                request.Description,
                storage.Schema,
                storage.Table,
                storage.PrimaryKeyColumn,
                storage.GeometryColumn,
                effectiveGeometryType,
                srid,
                storage.StorageSrid,
                extent,
                request.Enabled,
                storage.StorageOptionsJson,
                cancellationToken);

            await InsertFieldsAsync(connection, transaction, layerId, fields, cancellationToken);

            if (managedSchema is not null)
            {
                await PointLayerAtManagedCopyAsync(
                    transaction, new ManagedLayerRows(managedSchema, layerId, effectiveGeometryType), srid, cancellationToken)
                    .ConfigureAwait(false);
            }

            var refreshedExtent = await RefreshLayerExtentAsync(connection, transaction, layerId, cancellationToken);
            var timeColumns = TimeColumnsForPublish(request, fields);
            var timeSpan = refreshedExtent is { Source: var refreshedLayer } && timeColumns is not null
                ? await ReadLayerTimeSpanAsync(transaction, new LayerTimeScan(refreshedLayer, timeColumns), cancellationToken)
                    .ConfigureAwait(false)
                : null;

            await EnsureServiceLayerAsync(connection, transaction, serviceName, layerId, cancellationToken);
            await UpdateServiceExtentAsync(connection, transaction, serviceName, cancellationToken);

            // Project into the Metadata v2 graph inside the SAME database transaction as the layer
            // rows when the metadata store shares this database, so both commit or roll back atomically.
            var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
                .ConfigureAwait(false);
            var metadataMutation = await UpsertPublishedLayerMetadataV2Async(
                    serviceName,
                    request,
                    layerId,
                    storage,
                    request.CreateEditableCopy ? primaryKeyColumn!.Name : storage.PrimaryKeyColumn,
                    request.CreateEditableCopy ? geometryColumn : storage.GeometryColumn,
                    effectiveGeometryType,
                    srid,
                    storageCoordinateEpoch,
                    fields,
                    new LayerDataExtent(refreshedExtent?.Extent, timeSpan),
                    publicationCapabilities,
                    publicationScope,
                    requireExistingScopedService: !serviceCreated && publicationScope.Namespace is not null,
                    sharedMetadataTransaction,
                    cancellationToken)
                .ConfigureAwait(false);

            if (connectionLease is not null)
            {
                await connectionLease.VerifyAliveAsync(cancellationToken).ConfigureAwait(false);
            }

            await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
            await NotifyMetadataTransactionCommittedAsync(metadataMutation, cancellationToken).ConfigureAwait(false);

            return new PublishedLayerSummary
            {
                StorageLayerId = layerId,
                ServiceLayerIndex = metadataMutation?.ServiceLayerIndex,
                LayerName = request.LayerName.Trim(),
                Description = request.Description,
                License = request.SourceGovernance?.License,
                Attribution = request.SourceGovernance?.Attribution,
                Publisher = request.SourceGovernance?.Publisher,
                LicenseUrl = request.SourceGovernance?.EffectiveLicenseUrl,
                SourceUrl = request.SourceGovernance?.SourceUrl,
                Schema = storage.Schema,
                Table = storage.Table,
                GeometryType = effectiveGeometryType,
                Srid = srid,
                PrimaryKey = storage.PrimaryKeyColumn,
                FieldCount = fields.Count,
                Enabled = request.Enabled,
                ServiceName = serviceName,
                MetadataRevision = metadataMutation?.PersistedGraph.Revision,
                StorageMode = storage.IsManagedStore ? ManagedStorageModeName : SourceStorageModeName,
                Capabilities = publicationCapabilities,
                Warnings = publishedNames?.Warnings is { Count: > 0 } warnings ? warnings : null,
                InvalidGeometryCheck = validation.Checks.FirstOrDefault(static check => check.Code == "invalid-geometries")
            };
        }
    }

    public Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
        string connectionString,
        int layerId,
        string serviceName,
        bool enabled,
        CancellationToken cancellationToken = default)
        => LinkExistingLayerToServiceAsync(connectionString, layerId, serviceName, enabled, null, cancellationToken);

    public async Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
        string connectionString,
        int layerId,
        string serviceName,
        bool enabled,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (layerId < 0)
        {
            return null;
        }

        var normalizedService = NormalizeServiceName(serviceName);
        await ValidateTenantAccessAsync(normalizedService, null, null, cancellationToken).ConfigureAwait(false);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var storageScope = await ResolveLayerStorageScopeAsync(connection, transaction,
            new HashSet<int> { layerId }, connectionId, cancellationToken).ConfigureAwait(false);
        await ValidateTenantAccessAsync(normalizedService, new HashSet<int> { layerId }, storageScope, cancellationToken).ConfigureAwait(false);

        var sharedMetadataTransaction = await TryResolveSharedMetadataTransactionAsync(transaction, cancellationToken)
            .ConfigureAwait(false);
        var (linkGraph, _) = await LoadCurrentOrEmptyGraphAsync(sharedMetadataTransaction, cancellationToken)
            .ConfigureAwait(false);
        ValidateLegacyLinkScope(linkGraph, normalizedService, layerId, storageScope);

        var layer = await GetLayerSummaryByIdAsync(connection, transaction, layerId, cancellationToken)
            .ConfigureAwait(false);
        if (layer == null)
        {
            return null;
        }

        await EnsureServiceAsync(connection, transaction, normalizedService, layer.Srid, null, cancellationToken)
            .ConfigureAwait(false);
        await EnsureServiceLayerAsync(connection, transaction, normalizedService, layerId, cancellationToken)
            .ConfigureAwait(false);

        var linkedLayer = await GetLayerSummaryAsync(connection, transaction, layerId, normalizedService, cancellationToken)
            .ConfigureAwait(false);

        MetadataV2GraphMutation? metadataMutation = null;
        if (linkedLayer is not null)
        {
            linkedLayer = CloneWithEnabled(linkedLayer, enabled);
            metadataMutation = await UpsertLinkedLayerMetadataV2Async(
                    new LinkedLayerChange(normalizedService, linkedLayer, storageScope),
                    sharedMetadataTransaction,
                    cancellationToken)
                .ConfigureAwait(false);
            await WriteLayersEnabledFromGraphAsync(
                    new LayerEnabledWrite(
                        transaction,
                        new LayerLifecycleChange { LayerIds = [layerId], Enabled = enabled, StorageScope = storageScope },
                        metadataMutation.PersistedGraph),
                    cancellationToken)
                .ConfigureAwait(false);
            linkedLayer = HydrateSourceGovernance(
                linkedLayer,
                metadataMutation.PersistedGraph,
                normalizedService, storageScope);
        }

        await UpdateServiceExtentAsync(connection, transaction, normalizedService, cancellationToken)
            .ConfigureAwait(false);

        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(metadataMutation, cancellationToken).ConfigureAwait(false);

        return linkedLayer;
    }

    private static IDisposable? OpenCommittedSchemaScope(
        string connectionString,
        string? fingerprint,
        VerifiedCommittedSinkPublication? source,
        string? schema,
        string? table)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        if (source is null || source.ConnectionId == Guid.Empty ||
            !string.Equals(source.Schema, schema, StringComparison.Ordinal) ||
            !string.Equals(source.Table, table, StringComparison.Ordinal) ||
            !string.Equals(source.EndpointFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) ||
            !ConnectionEndpointFingerprint.Matches(connectionString, fingerprint))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "The registered connection endpoint does not match the committed sink output.");
        }

        return CommittedExternalSchemaPublication.Begin();
    }

    public async Task<TablePublishValidationResult> ValidateTableForPublishAsync(
        string connectionString,
        TablePublishValidationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        using var pinnedSchema = OpenCommittedSchemaScope(
            connectionString, request.ConnectionEndpointFingerprint,
            request.CommittedSinkPublication, request.Schema, request.Table);

        return await ValidateTableForPublishCoreAsync(connectionString, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TablePublishValidationResult> ValidateTableForPublishCoreAsync(
        string connectionString, TablePublishValidationRequest request, CancellationToken cancellationToken,
        NpgsqlConnection? existingConnection = null)
    {
        var schema = request.Schema?.Trim() ?? string.Empty;
        var table = request.Table?.Trim() ?? string.Empty;
        var serviceName = NormalizeServiceName(request.ServiceName);
        var checks = new List<TablePublishValidationCheck>();

        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrWhiteSpace(table))
        {
            checks.Add(Error("source-table", "Schema and table are required."));
            return BuildValidationResult(request, serviceName, null, null, null, checks);
        }

        if (!IsSafeIdentifier(schema) || !IsSafeIdentifier(table))
        {
            checks.Add(Error("source-table", "Schema or table contains invalid characters.", null, $"{schema}.{table}"));
            return BuildValidationResult(request, serviceName, null, null, null, checks);
        }

        checks.Add(Pass("source-table", $"Source table identifier '{schema}.{table}' is syntactically valid."));

        if (!CommittedSinkSchemaGate.Allows(_schemaConfiguration, _schemaContext?.CurrentSchema, schema))
        {
            checks.Add(Error("source-table", CommittedSinkSchemaGate.RefusalMessage(_schemaConfiguration, schema, table), $"{schema}.{table}", null));
            return BuildValidationResult(request, serviceName, null, null, null, checks);
        }

        // The publish path checks the name itself, with the target folder this request lacks.
        if (existingConnection is null &&
            await NewServiceNameErrorAsync(serviceName, request.PublicName, cancellationToken).ConfigureAwait(false) is { } nameError)
        {
            return BuildValidationResult(request, serviceName, null, null, null, [.. checks, nameError]);
        }

        await using var ownedConnection = existingConnection is null ? new NpgsqlConnection(connectionString) : null;
        var connection = existingConnection ?? ownedConnection!;
        if (ownedConnection is not null)
        {
            await connection.OpenAsync(cancellationToken);
        }
        var tableInfo = await ResolveTableInfoForValidationAsync(
                connection,
                new PostGisTableLookup { Schema = schema, Table = table, GeometryColumn = request.GeometryColumn },
                cancellationToken)
            .ConfigureAwait(false);
        if (tableInfo == null)
        {
            checks.Add(Error(
                "source-table",
                $"Table '{schema}.{table}' was not found.",
                $"{schema}.{table}",
                null));
            return BuildValidationResult(request, serviceName, null, null, null, checks);
        }

        checks.Add(Pass("source-table", $"Table '{schema}.{table}' is discoverable."));

        var selectedColumns = ResolveSelectedColumnsForValidation(tableInfo.Columns, request.Fields, checks);
        if (selectedColumns.Count == 0)
        {
            checks.Add(Error("selected-fields", "No publishable fields were selected."));
        }
        else
        {
            checks.Add(Pass("selected-fields", $"{selectedColumns.Count} field(s) selected for publishing."));
        }

        var geometryColumn = ResolveGeometryColumnForValidation(tableInfo, request.GeometryColumn, checks);
        var geometryType = ResolveGeometryTypeForValidation(tableInfo, checks);
        var primaryKeyName = ResolvePrimaryKeyForValidation(
            tableInfo.Columns,
            selectedColumns,
            request.PrimaryKey,
            request.ManagedStore,
            checks);
        var inspection = new SourceRowInspection
        {
            Connection = connection,
            Source = new PostGisTableLookup { Schema = schema, Table = table, GeometryColumn = geometryColumn },
            TableInfo = tableInfo,
            Request = request,
            Checks = checks,
            PrimaryKeyName = primaryKeyName
        };
        await AddSourceKeyCheckAsync(inspection, primaryKeyName, cancellationToken).ConfigureAwait(false);
        var serviceSrid = await ResolveExistingServiceSridAsync(connection, serviceName, cancellationToken)
            .ConfigureAwait(false);
        GeometryHealth? geometryHealth = null;
        long? nonSpatialRowCount = null;
        if (!string.IsNullOrWhiteSpace(geometryColumn) &&
            geometryColumn!.Equals(tableInfo.GeometryColumn, StringComparison.OrdinalIgnoreCase))
        {
            geometryHealth = await InspectSpatialRowsAsync(inspection, cancellationToken).ConfigureAwait(false);
            geometryType = ResolveGenericGeometryTypeForValidation(inspection, geometryHealth, geometryType);
        }
        else if (string.IsNullOrWhiteSpace(geometryColumn))
        {
            nonSpatialRowCount = await InspectNonSpatialRowsAsync(inspection, cancellationToken).ConfigureAwait(false);
        }

        var (sourceSrid, targetSrid) = ResolveValidationSrids(inspection, geometryHealth, serviceSrid);

        // A managed-store publication is an independent copy of the source rows, so an existing
        // layer over the same table is not a conflict.
        if (!request.ManagedStore)
        {
            // A layer published from one geometry type of a mixed or generic table is keyed by its view.
            var publishedFamily = checks.Any(check => check.Code == "mixed-geometry" && check.Severity == SeverityWarning)
                ? MixedGeometryFamily(request.GeometryType) ?? MixedGeometryFamily(geometryType)
                : null;
            var layerTable = publishedFamily is null ? table : GeometryFamilyViews.ViewName(table, publishedFamily);
            await AddExistingLayerCheckAsync(connection, schema, layerTable, checks, cancellationToken)
                .ConfigureAwait(false);
        }

        return BuildValidationResult(
            request,
            serviceName,
            tableInfo,
            new ResolvedPublishValidation(
                geometryColumn,
                geometryType,
                primaryKeyName,
                serviceSrid,
                targetSrid)
            {
                SourceSrid = string.IsNullOrWhiteSpace(geometryColumn) ? tableInfo.Srid : sourceSrid
            },
            geometryHealth,
            checks,
            nonSpatialRowCount);
    }

    private async Task<TablePublishValidationCheck?> NewServiceNameErrorAsync(
        string serviceName, string? publicName, CancellationToken cancellationToken)
    {
        var (graph, _) = await LoadCurrentOrEmptyGraphAsync(cancellationToken).ConfigureAwait(false);
        return PublishedServiceOrganization.NewServiceNameProblem(graph, serviceName, publicName) is { } problem
            ? Error("service-name", problem, null, publicName ?? serviceName)
            : null;
    }

    public Task<PublishedLayerSummary?> SetLayerEnabledAsync(
        string connectionString,
        int layerId,
        string serviceName,
        bool enabled,
        CancellationToken cancellationToken = default)
        => SetLayerEnabledAsync(connectionString, layerId, serviceName, enabled, null, cancellationToken);

    public async Task<PublishedLayerSummary?> SetLayerEnabledAsync(
        string connectionString,
        int layerId,
        string serviceName,
        bool enabled,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (layerId < 0)
        {
            return null;
        }

        var normalizedService = NormalizeServiceName(serviceName);
        await ValidateTenantAccessAsync(normalizedService, null, null, cancellationToken).ConfigureAwait(false);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var storageScope = await ResolveLayerStorageScopeAsync(connection, transaction,
            new HashSet<int> { layerId }, connectionId, cancellationToken).ConfigureAwait(false);
        await ValidateTenantAccessAsync(normalizedService, new HashSet<int> { layerId }, storageScope, cancellationToken).ConfigureAwait(false);

        var layer = await GetLayerSummaryAsync(connection, transaction, layerId, normalizedService, cancellationToken);
        if (layer == null)
        {
            return null;
        }

        // Resolve response-only governance before changing transactional state. A graph read failure
        // must not turn a successfully committed enablement change into an apparent request failure.
        var hydratedLayers = await HydrateSourceGovernanceAsync([layer], normalizedService, storageScope, cancellationToken)
            .ConfigureAwait(false);
        layer = hydratedLayers[0];

        await ValidateTenantAccessAsync(normalizedService, new HashSet<int> { layerId }, storageScope, cancellationToken).ConfigureAwait(false);
        var metadataMutation = await ApplyLayerLifecycleAsync(
                transaction,
                new LayerLifecycleChange { LayerIds = [layerId], Enabled = enabled, StorageScope = storageScope, ServiceName = normalizedService },
                cancellationToken)
            .ConfigureAwait(false);
        layer = CloneWithEnabled(layer, enabled);

        await UpdateServiceExtentAsync(connection, transaction, normalizedService, cancellationToken);
        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(metadataMutation, cancellationToken).ConfigureAwait(false);
        return layer;
    }

    public Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
        string connectionString,
        string serviceName,
        bool enabled,
        CancellationToken cancellationToken = default)
        => SetServiceLayersEnabledAsync(connectionString, serviceName, enabled, null, cancellationToken);

    public async Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
        string connectionString,
        string serviceName,
        bool enabled,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var normalizedService = NormalizeServiceName(serviceName);
        await ValidateTenantAccessAsync(normalizedService, null, null, cancellationToken).ConfigureAwait(false);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var layerIds = await ListServiceLayerIdsAsync(
                connection,
                transaction,
                normalizedService,
                cancellationToken)
            .ConfigureAwait(false);

        var storageScope = await ResolveLayerStorageScopeAsync(connection, transaction,
            layerIds.ToHashSet(), connectionId, cancellationToken).ConfigureAwait(false);

        await ValidateTenantAccessAsync(normalizedService, layerIds.ToHashSet(), storageScope, cancellationToken).ConfigureAwait(false);

        var metadataMutation = await ApplyLayerLifecycleAsync(
                transaction,
                new LayerLifecycleChange { LayerIds = layerIds.ToHashSet(), Enabled = enabled, StorageScope = storageScope, ServiceName = normalizedService },
                cancellationToken)
            .ConfigureAwait(false);

        await UpdateServiceExtentAsync(connection, transaction, normalizedService, cancellationToken);
        var layers = await ReadPublishedLayersAsync(
                new PublishedLayerReadScope(connection, transaction,
                    new ConnectionLayerScope(normalizedService, null, ManagedDataConnection.Id)),
                cancellationToken)
            .ConfigureAwait(false);
        var hydratedLayers = (await HydrateSourceGovernanceAsync(layers, normalizedService, storageScope, cancellationToken)
                .ConfigureAwait(false))
            .Select(layer => CloneWithEnabled(layer, enabled))
            .ToArray();
        await FeatureDataAccess.CommitEditTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(metadataMutation, cancellationToken).ConfigureAwait(false);
        return hydratedLayers;
    }

    public Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
        string connectionString,
        string serviceName,
        CancellationToken cancellationToken = default)
        => RefreshLayerExtentsAsync(connectionString, serviceName, null, cancellationToken);

    public async Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
        string connectionString,
        string serviceName,
        Guid? connectionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var normalizedService = NormalizeServiceName(serviceName);
        await ValidateTenantAccessAsync(normalizedService, null, null, cancellationToken).ConfigureAwait(false);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        if (!await ServiceExistsAsync(connection, transaction, normalizedService, cancellationToken)
                .ConfigureAwait(false))
        {
            return null;
        }

        var layerIds = await ListServiceLayerIdsAsync(
                connection,
                transaction,
                normalizedService,
                cancellationToken)
            .ConfigureAwait(false);

        var layerIdSet = layerIds.ToHashSet();
        var storageScope = await ResolveLayerStorageScopeAsync(connection, transaction, layerIdSet, connectionId, cancellationToken)
            .ConfigureAwait(false);
        await ValidateTenantAccessAsync(normalizedService, layerIdSet, storageScope, cancellationToken).ConfigureAwait(false);
        var refresh = new ServiceLayerExtentRefresh(normalizedService, layerIds, storageScope)
        {
            VerifyAccess = graph => ValidateTenantAccess(graph, serviceName: null, layerIdSet, _tenantContext?.TenantId, storageScope)
        };
        var (result, extentSnapshot) = await RefreshServiceLayerExtentsAsync(transaction, refresh, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        await NotifyMetadataTransactionCommittedAsync(extentSnapshot, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 8201,
            Level = LogLevel.Error,
            Message = "Failed to discover tables for layer publishing")]
        public static partial void TableDiscoveryFailed(ILogger logger, Exception exception);

        [LoggerMessage(
            EventId = 8202,
            Level = LogLevel.Information,
            Message = "Materialized {FeatureCount} features for published layer {LayerId}")]
        public static partial void LayerMaterialized(ILogger logger, int layerId, int featureCount);

        [LoggerMessage(
            EventId = 8203,
            Level = LogLevel.Information,
            Message = "Rebuilt canonical feature snapshot with {FeatureCount} features for published layer {LayerId}")]
        public static partial void LayerSnapshotRefreshed(ILogger logger, int layerId, int featureCount);

        [LoggerMessage(
            EventId = 8204,
            Level = LogLevel.Information,
            Message = "Materialized {RowsMaterialized} of {RowsTotal} features for layer {LayerId}")]
        public static partial void SnapshotBatchMaterialized(ILogger logger, long rowsMaterialized, long rowsTotal, int layerId);

        [LoggerMessage(
            EventId = 8205,
            Level = LogLevel.Warning,
            Message = "Layer {LayerId} snapshot progress was not recorded")]
        public static partial void SnapshotProgressFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(
            EventId = 8208,
            Level = LogLevel.Warning,
            Message = "Source scan for publish validation stopped after {TimeoutSeconds} seconds")]
        public static partial void SourceScanTimedOut(ILogger logger, int timeoutSeconds);

        [LoggerMessage(
            EventId = 8218,
            Level = LogLevel.Warning,
            Message = "Rows copied for unpublished layer {LayerId} were not removed")]
        public static partial void UnpublishedRowsNotDiscarded(ILogger logger, int layerId, Exception exception);
    }

    private sealed record LayerFieldInsert(
        string Name,
        MetadataV2FieldType Type,
        int? MaxLength,
        bool Nullable,
        string? Description,
        object? DefaultValue = null,
        MetadataV2FieldDomain? Domain = null)
    {
        public string? SourceColumn { get; init; }

        public bool Publishes(string requestedColumn)
            => Name.Equals(requestedColumn, StringComparison.OrdinalIgnoreCase)
                || string.Equals(SourceColumn, requestedColumn, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record LayerExtentInsert(
        double MinX,
        double MinY,
        double MaxX,
        double MaxY,
        int Srid);

    private sealed record LayerExtentRefreshMetadata(
        int LayerId,
        string LayerName,
        string Schema,
        string Table,
        string GeometryColumn,
        int SourceSrid,
        bool IsManagedStore,
        int PublishedSrid);

    private readonly record struct GeometryHealth(
        long FeatureCount,
        long NullGeometryCount,
        long InvalidGeometryCount,
        int DistinctGeometryTypeCount,
        int? MinSrid,
        int? MaxSrid)
    {
        // Point, LineString and Polygon row counts, single and multi parts together.
        public long[] FamilyRowCounts { get; init; } = [0L, 0L, 0L];

        public long SampledNonNullRows { get; init; }

        public long RowsOfFamily(string family) => family switch
        {
            "Point" => FamilyRowCounts[0],
            "LineString" => FamilyRowCounts[1],
            "Polygon" => FamilyRowCounts[2],
            _ => 0
        };

        public string? SingleSampledFamily()
        {
            if (SampledNonNullRows <= 0 || FamilyRowCounts.Length < 3)
            {
                return null;
            }

            var familyTotal = FamilyRowCounts[0] + FamilyRowCounts[1] + FamilyRowCounts[2];
            if (familyTotal != SampledNonNullRows)
            {
                return null;
            }

            var hasPoint = FamilyRowCounts[0] > 0;
            var hasLine = FamilyRowCounts[1] > 0;
            var hasPolygon = FamilyRowCounts[2] > 0;
            return (hasPoint, hasLine, hasPolygon) switch
            {
                (true, false, false) => "Point",
                (false, true, false) => "LineString",
                (false, false, true) => "Polygon",
                _ => null
            };
        }
    }

    private sealed record GeometryFamilyView
    {
        public required string Schema { get; init; }

        public required string SourceTable { get; init; }

        public required string GeometryColumn { get; init; }

        public required string Family { get; init; }

        public string ViewName => GeometryFamilyViews.ViewName(SourceTable, Family);
    }

    private readonly record struct ResolvedPublishValidation(
        string? GeometryColumn,
        string? GeometryType,
        string? PrimaryKey,
        int? ServiceSrid,
        int? TargetSrid)
    {
        public int? SourceSrid { get; init; }
    }

    internal sealed record MetadataV2GraphMutation(
        MetadataV2Graph PreviousGraph,
        MetadataV2Graph PersistedGraph,
        string PersistedEtag)
    {
        public int? ServiceLayerIndex { get; init; }

        public MetadataV2GraphSnapshot? PendingCommitSnapshot { get; init; }
    }
}
