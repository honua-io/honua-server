// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

using Honua.Db.Postgres.Features.Infrastructure;
namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresMigrationCatalogWriter : IMigrationCatalogWriter
{
    private static readonly string[] _defaultFormats = ["JSON", "GeoJSON"];
    private static readonly string[] _defaultCapabilities = ["Query", "Extract"];

    private readonly ILogger<PostgresMigrationCatalogWriter> _logger;
    private readonly NpgsqlDataSource? _dataSource;
    private readonly IReadOnlyList<string> _metadataSchemas;
    private readonly string _quotedMetadataSchema;

    public PostgresMigrationCatalogWriter(
        ILogger<PostgresMigrationCatalogWriter> logger,
        PostgresSchemaConfiguration? schemaConfiguration = null,
        NpgsqlDataSource? dataSource = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataSource = dataSource;
        _metadataSchemas = schemaConfiguration?.MetadataSchemas ?? [PostgresSchemaConfiguration.DefaultMetadataSchema];
        _quotedMetadataSchema = SchemaSearchPath.ValidateAndQuote(
            schemaConfiguration?.MetadataSchema ?? PostgresSchemaConfiguration.DefaultMetadataSchema);
    }

    private NpgsqlConnection CreateConnection(string connectionString) =>
        _dataSource is not null && string.Equals(connectionString, _dataSource.ConnectionString, StringComparison.Ordinal)
            ? _dataSource.CreateConnection()
            : new NpgsqlConnection(connectionString);

    public async Task<MigrationCatalogWriteOutcome> EnsureCatalogServiceAsync(
        string connectionString,
        MigrationCatalogServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ServiceName);

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Idempotent upsert: ON CONFLICT (service_name) DO NOTHING lets the apply
        // plan re-run safely against the same target without duplicating catalog rows.
        var sql = $"""
            INSERT INTO {_quotedMetadataSchema}.services (
                service_name,
                description,
                srid,
                supported_formats,
                capabilities
            )
            VALUES (@serviceName, @description, @srid, @formats, @capabilities)
            ON CONFLICT (service_name) DO NOTHING
            RETURNING service_name;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@serviceName", request.ServiceName);
        command.Parameters.AddWithValue("@description", request.Description);
        command.Parameters.AddWithValue("@srid", request.Srid);
        command.Parameters.AddWithValue("@formats", _defaultFormats);
        command.Parameters.AddWithValue("@capabilities", _defaultCapabilities);

        var inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var outcome = inserted is null
            ? MigrationCatalogWriteOutcome.AlreadyExists
            : MigrationCatalogWriteOutcome.Created;

        Log.CatalogServicePersisted(_logger, request.EntryKind, request.ServiceName, outcome.ToString());
        return outcome;
    }

    public async Task<MigrationCatalogWriteOutcome> EnsureDataSourceAsync(
        string connectionString,
        MigrationDataSourceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DataSourceType);

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Idempotent upsert on (source_kind, source_id). Slice 2 deliberately
        // does not overwrite existing rows because the source-of-truth for a
        // migrated data source is the source system being scanned, not the
        // Honua catalog.
        const string sql = """
            INSERT INTO honua.migration_data_sources (
                source_kind,
                source_id,
                data_source_type,
                workspace_name,
                display_name,
                connection_summary
            )
            VALUES (@sourceKind, @sourceId, @dataSourceType, @workspaceName, @displayName, @connectionSummary)
            ON CONFLICT (source_kind, source_id) DO NOTHING
            RETURNING source_id;
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@sourceKind", request.SourceKind);
        command.Parameters.AddWithValue("@sourceId", request.SourceId);
        command.Parameters.AddWithValue("@dataSourceType", request.DataSourceType);
        command.Parameters.AddWithValue("@workspaceName", (object?)request.WorkspaceName ?? DBNull.Value);
        command.Parameters.AddWithValue("@displayName", request.DisplayName ?? request.SourceId);
        command.Parameters.AddWithValue("@connectionSummary", request.ConnectionSummary);

        var inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var outcome = inserted is null
            ? MigrationCatalogWriteOutcome.AlreadyExists
            : MigrationCatalogWriteOutcome.Created;

        Log.DataSourcePersisted(_logger, request.DataSourceType, request.SourceId, outcome.ToString());
        return outcome;
    }

    public async Task<MigrationFeatureCopyOutcome> CopyFeatureDataAsync(
        string connectionString,
        MigrationFeatureCopyRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetSchema);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetTable);

        // Defense in depth: never interpolate identifiers that did not pass the
        // safe-identifier guard. Callers should already have validated, but
        // double-check here so the writer never composes hostile SQL.
        if (!IsSafeIdentifier(request.SourceSchema) ||
            !IsSafeIdentifier(request.SourceTable) ||
            !IsSafeIdentifier(request.TargetSchema) ||
            !IsSafeIdentifier(request.TargetTable))
        {
            throw new ArgumentException("Identifiers must be ASCII letter/digit/underscore only.", nameof(request));
        }

        // Neither side of a feature copy may be the metadata schema or a system schema.
        if (ImportTargetSchemaPolicy.IsReserved(request.SourceSchema, _metadataSchemas) ||
            ImportTargetSchemaPolicy.IsReserved(request.TargetSchema, _metadataSchemas))
        {
            throw new ArgumentException(ImportTargetSchemaPolicy.ReservedSchemaMessage, nameof(request));
        }

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Ensure the data schema exists.
        await using (var ensureSchema = new NpgsqlCommand(
            $"CREATE SCHEMA IF NOT EXISTS \"{request.TargetSchema}\";",
            connection))
        {
            await ensureSchema.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Confirm the source table exists in this database. If not, return
        // SourceMissing so the executor can record a manual-review step.
        const string sourceExistsSql = """
            SELECT 1
            FROM information_schema.tables
            WHERE table_schema = @schema AND table_name = @table
            LIMIT 1;
            """;
        await using (var sourceCheck = new NpgsqlCommand(sourceExistsSql, connection))
        {
            sourceCheck.Parameters.AddWithValue("@schema", request.SourceSchema);
            sourceCheck.Parameters.AddWithValue("@table", request.SourceTable);
            var found = await sourceCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                Log.FeatureCopySourceMissing(_logger, request.SourceSchema, request.SourceTable);
                return new MigrationFeatureCopyOutcome
                {
                    Status = MigrationFeatureCopyStatus.SourceMissing,
                    RowCount = 0
                };
            }
        }

        // Idempotency: a target this writer filled from the same source is reused with its
        // current row count. Any other existing target holds data this layer must not serve.
        const string targetExistsSql = """
            SELECT 1
            FROM information_schema.tables
            WHERE table_schema = @schema AND table_name = @table
            LIMIT 1;
            """;
        bool targetExists;
        await using (var targetCheck = new NpgsqlCommand(targetExistsSql, connection))
        {
            targetCheck.Parameters.AddWithValue("@schema", request.TargetSchema);
            targetCheck.Parameters.AddWithValue("@table", request.TargetTable);
            targetExists = (await targetCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) is not null;
        }

        var targetIdent = $"\"{request.TargetSchema}\".\"{request.TargetTable}\"";
        var sourceIdent = $"\"{request.SourceSchema}\".\"{request.SourceTable}\"";

        if (targetExists)
        {
            return await ReportExistingTargetAsync(connection, request, cancellationToken).ConfigureAwait(false);
        }

        // First apply: create the target table with the same columns as the source
        // (including geometry typmod / SRID) then copy all rows. Wrap the
        // structure + data steps in a transaction so a failure mid-copy leaves
        // no half-populated table behind.
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var createCmd = new NpgsqlCommand(
                $"CREATE TABLE {targetIdent} (LIKE {sourceIdent} INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING IDENTITY INCLUDING INDEXES);"
                    + ImportTableOwnership.MarkSql(request.TargetSchema, request.TargetTable),
                connection,
                transaction))
            {
                await createCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var target = new FeatureCopyTarget(connection, transaction, targetIdent);
            await ReplaceSourceSequenceDefaultsAsync(target, cancellationToken).ConfigureAwait(false);

            await using (var copyCmd = new NpgsqlCommand(
                $"INSERT INTO {targetIdent} OVERRIDING SYSTEM VALUE SELECT * FROM {sourceIdent};",
                connection,
                transaction))
            {
                await copyCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await AdvanceIdentitySequencesPastCopiedRowsAsync(target, cancellationToken).ConfigureAwait(false);
            await RecordCopySourceAsync(target, request, cancellationToken).ConfigureAwait(false);

            await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        }

        var rowCount = await CountRowsAsync(connection, targetIdent, cancellationToken).ConfigureAwait(false);
        Log.FeatureCopyCompleted(_logger, request.SourceSchema, request.SourceTable, request.TargetSchema, request.TargetTable, rowCount);
        return new MigrationFeatureCopyOutcome
        {
            Status = MigrationFeatureCopyStatus.Copied,
            RowCount = rowCount
        };
    }

    public async Task<MigrationCatalogWriteOutcome> EnsureStyleAsync(
        string connectionString,
        MigrationStyleRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TargetStyleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StyleName);

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // Idempotent upsert on (source_kind, source_id). Conversion evidence is
        // refreshed on replay, and a conservatively staged manual-review row may
        // be promoted to applied only after the live style catalogs succeed.
        const string sql = """
            INSERT INTO honua.migration_styles (
                source_kind,
                source_id,
                workspace_name,
                style_name,
                source_format,
                source_language_version,
                target_style_id,
                source_body,
                converted_body,
                converted_format,
                diagnostics,
                review_disposition
            )
            VALUES (
                @sourceKind,
                @sourceId,
                @workspaceName,
                @styleName,
                @sourceFormat,
                @sourceLanguageVersion,
                @targetStyleId,
                @sourceBody,
                @convertedBody,
                @convertedFormat,
                CAST(@diagnostics AS jsonb),
                @reviewDisposition
            )
            ON CONFLICT (source_kind, source_id) DO UPDATE SET
                workspace_name = EXCLUDED.workspace_name,
                style_name = EXCLUDED.style_name,
                source_format = EXCLUDED.source_format,
                source_language_version = EXCLUDED.source_language_version,
                target_style_id = EXCLUDED.target_style_id,
                source_body = EXCLUDED.source_body,
                converted_body = EXCLUDED.converted_body,
                converted_format = EXCLUDED.converted_format,
                diagnostics = EXCLUDED.diagnostics,
                review_disposition = EXCLUDED.review_disposition
            RETURNING (xmax = 0);
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@sourceKind", request.SourceKind);
        command.Parameters.AddWithValue("@sourceId", request.SourceId);
        command.Parameters.AddWithValue("@workspaceName", (object?)request.WorkspaceName ?? DBNull.Value);
        command.Parameters.AddWithValue("@styleName", request.StyleName);
        command.Parameters.AddWithValue("@sourceFormat", request.SourceFormat);
        command.Parameters.AddWithValue("@sourceLanguageVersion", (object?)request.SourceLanguageVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("@targetStyleId", request.TargetStyleId);
        command.Parameters.AddWithValue("@sourceBody", (object?)request.SourceBody ?? DBNull.Value);
        command.Parameters.AddWithValue("@convertedBody", (object?)request.ConvertedBody ?? DBNull.Value);
        command.Parameters.AddWithValue("@convertedFormat", (object?)request.ConvertedFormat ?? DBNull.Value);
        command.Parameters.AddWithValue("@diagnostics", string.IsNullOrWhiteSpace(request.DiagnosticsJson) ? "[]" : request.DiagnosticsJson);
        command.Parameters.AddWithValue("@reviewDisposition", request.ReviewDisposition);

        var inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var outcome = inserted is true
            ? MigrationCatalogWriteOutcome.Created
            : MigrationCatalogWriteOutcome.AlreadyExists;

        Log.StylePersisted(_logger, request.SourceFormat, request.SourceId, request.ReviewDisposition, outcome.ToString());
        return outcome;
    }

    public async Task<MigrationRelationshipApplyOutcome[]> EnsureRelationshipsAsync(
        string connectionString,
        IMetadataV2GraphStore? graphStore,
        MigrationRelationshipApplyRequest[] requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Length == 0)
        {
            return [];
        }

        var orderedRequests = requests
            .OrderBy(static r => r.OriginLayerId)
            .ThenBy(static r => r.SourceRelationshipId, StringComparer.Ordinal)
            .ToArray();

        var simpleRequests = new List<MigrationRelationshipApplyRequest>();
        var compositeRequests = new List<MigrationRelationshipApplyRequest>();
        foreach (var request in orderedRequests)
        {
            if (request.Composite)
            {
                compositeRequests.Add(request);
            }
            else
            {
                simpleRequests.Add(request);
            }
        }

        var decisions = new Dictionary<string, MigrationRelationshipApplyOutcome>(StringComparer.Ordinal);
        var graphOutcomes = new Dictionary<string, GraphRelationshipOutcome>(StringComparer.Ordinal);
        var v1Requests = new List<MigrationRelationshipApplyRequest>(simpleRequests);

        // honua.relationships.relationship_type stores the GSR role, not composite
        // ownership. A v1-only write would publish the relationship as simple.
        if (compositeRequests.Count > 0 && graphStore is null)
        {
            foreach (var request in compositeRequests)
            {
                decisions[OutcomeKey(request)] = DeferredComposite(
                    request,
                    "Composite ownership requires a Metadata v2 graph and was not rewritten as a simple relationship.");
            }
        }

        if (graphStore is not null && simpleRequests.Count > 0)
        {
            var simpleGraph = await ApplyRelationshipGraphPatchAsync(
                graphStore, simpleRequests.ToArray(), cancellationToken).ConfigureAwait(false);
            foreach (var pair in simpleGraph)
            {
                graphOutcomes[pair.Key] = pair.Value;
            }
        }

        if (graphStore is not null && compositeRequests.Count > 0)
        {
            var plan = await ApplyPlannedCompositeRelationshipsAsync(
                graphStore, compositeRequests, cancellationToken).ConfigureAwait(false);
            foreach (var decision in plan.Accepted)
            {
                var request = MatchCompositeRequest(compositeRequests, decision);
                graphOutcomes[OutcomeKey(request)] = new GraphRelationshipOutcome(decision.Outcome, decision.Message);
                v1Requests.Add(request);
            }

            foreach (var decision in plan.Rejected)
            {
                var request = MatchCompositeRequest(compositeRequests, decision);
                decisions[OutcomeKey(request)] = DeferredComposite(request, decision.Message);
            }
        }

        if (v1Requests.Count == 0)
        {
            Log.RelationshipsPersisted(_logger, 0, 0, graphStore is null ? "skipped" : "deferred");
            return MaterializeRelationshipOutcomes(orderedRequests, decisions);
        }

        await using var connection = CreateConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var v1Created = 0;
        var v1AlreadyExists = 0;

        foreach (var request in v1Requests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // V1 honua.relationships row: required for the FeatureServer
            // queryRelatedRecords path that reads from honua.relationships via the
            // shared IRelationshipStore. The unique key (layer_id, relationship_id)
            // keeps re-apply idempotent. Composite requests reach this insert only
            // after the Metadata v2 candidate kept their ownership flag.
            var v1Outcome = await InsertRelationshipRowAsync(connection, request, cancellationToken).ConfigureAwait(false);
            if (request.Composite && v1Outcome == MigrationCatalogWriteOutcome.AlreadyExists &&
                !await ExistingRelationshipMatchesAsync(connection, request, cancellationToken).ConfigureAwait(false))
            {
                decisions[OutcomeKey(request)] = DeferredComposite(request,
                    "The existing SQL relationship does not match the reviewed composite mapping. " +
                    "Related layer, role, name, and join fields must agree before this mapping can be accepted.");
                continue;
            }

            if (v1Outcome == MigrationCatalogWriteOutcome.Created)
            {
                v1Created++;
            }
            else
            {
                v1AlreadyExists++;
            }

            graphOutcomes.TryGetValue(OutcomeKey(request), out var graphOutcome);
            var combined = CombineRelationshipOutcomes(graphOutcome, v1Outcome, graphStore != null);
            decisions[OutcomeKey(request)] = new MigrationRelationshipApplyOutcome
            {
                SourceRelationshipId = request.SourceRelationshipId,
                Outcome = combined.Outcome,
                Message = combined.Message,
                TargetRelationshipRef = BuildTargetRelationshipRef(request)
            };
        }

        Log.RelationshipsPersisted(_logger, v1Created, v1AlreadyExists, graphStore == null ? "skipped" : "applied");
        return MaterializeRelationshipOutcomes(orderedRequests, decisions);
    }

    private static MigrationRelationshipApplyOutcome[] MaterializeRelationshipOutcomes(
        MigrationRelationshipApplyRequest[] orderedRequests,
        Dictionary<string, MigrationRelationshipApplyOutcome> decisions)
    {
        var results = new List<MigrationRelationshipApplyOutcome>(orderedRequests.Length);
        foreach (var request in orderedRequests)
        {
            if (!decisions.TryGetValue(OutcomeKey(request), out var decision))
            {
                throw new InvalidOperationException(
                    $"Relationship '{request.SourceRelationshipId}' produced no apply outcome.");
            }

            results.Add(decision);
        }

        return results.ToArray();
    }

    private static MigrationRelationshipApplyOutcome DeferredComposite(
        MigrationRelationshipApplyRequest request,
        string message)
        => new()
        {
            SourceRelationshipId = request.SourceRelationshipId,
            Outcome = MigrationCatalogWriteOutcome.AlreadyExists,
            Message = message,
            TargetRelationshipRef = BuildTargetRelationshipRef(request),
            Deferred = true
        };

    internal static async Task<Dictionary<string, GraphRelationshipOutcome>> ApplyRelationshipGraphPatchAsync(
        IMetadataV2GraphStore graphStore,
        MigrationRelationshipApplyRequest[] orderedRequests,
        CancellationToken cancellationToken)
    {
        // Group requests by origin layer so each resource's relationships list is
        // patched once per save instead of saving per relationship. Each save
        // increments the graph revision, so coalescing keeps the snapshot small
        // and avoids needless cache churn.
        const int MaxAttempts = 2;
        var outcomes = new Dictionary<string, GraphRelationshipOutcome>(StringComparer.Ordinal);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var graph = snapshot.Graph;
            var requestsByOrigin = orderedRequests
                .GroupBy(static r => r.OriginLayerId)
                .OrderBy(static g => g.Key);

            var updatedResources = graph.Resources.ToList();
            var resourcesById = updatedResources
                .Select(static (resource, index) => (resource, index))
                .ToDictionary(item => item.resource.Metadata.Id, item => item.index, StringComparer.Ordinal);
            var idAllocator = new ServiceRelationshipIdAllocator(graph, updatedResources);

            var graphChanged = false;
            var perRequestOutcomes = new Dictionary<string, GraphRelationshipOutcome>(StringComparer.Ordinal);

            foreach (var group in requestsByOrigin)
            {
                var originResourceId = BuildResourceId(group.Key);
                if (!resourcesById.TryGetValue(originResourceId, out var index))
                {
                    foreach (var req in group)
                    {
                        perRequestOutcomes[req.SourceRelationshipId] = new GraphRelationshipOutcome(
                            MigrationCatalogWriteOutcome.AlreadyExists,
                            $"Origin resource '{originResourceId}' not present in the Metadata v2 graph; v2 relationship entry skipped.");
                    }
                    continue;
                }

                var origin = updatedResources[index];
                var existingRelationships = origin.Relationships.ToList();
                var existingIds = new HashSet<string>(existingRelationships.Select(static r => r.Id), StringComparer.Ordinal);
                var originChanged = false;

                foreach (var req in group)
                {
                    var relationshipId = BuildRelationshipId(req);
                    if (existingIds.Contains(relationshipId))
                    {
                        perRequestOutcomes[req.SourceRelationshipId] = new GraphRelationshipOutcome(
                            MigrationCatalogWriteOutcome.AlreadyExists,
                            $"Relationship '{relationshipId}' already present on resource '{originResourceId}'; v2 graph entry unchanged.");
                        continue;
                    }

                    var assignedId = idAllocator.Allocate(BuildAllocationRequest(req, relationshipId));
                    existingRelationships.Add(BuildRelationshipMetadata(req, relationshipId, assignedId));
                    existingIds.Add(relationshipId);
                    perRequestOutcomes[req.SourceRelationshipId] = new GraphRelationshipOutcome(
                        MigrationCatalogWriteOutcome.Created,
                        assignedId == req.GeoServicesRelationshipId
                            ? $"Appended relationship '{relationshipId}' to resource '{originResourceId}' in the Metadata v2 graph."
                            : $"Appended relationship '{relationshipId}' (GeoServices id {assignedId}) to resource '{originResourceId}' in the Metadata v2 graph.");
                    originChanged = true;
                    graphChanged = true;
                }

                if (originChanged)
                {
                    updatedResources[index] = origin with { Relationships = existingRelationships };
                }
            }

            if (!graphChanged)
            {
                foreach (var kv in perRequestOutcomes)
                {
                    outcomes[kv.Key] = kv.Value;
                }
                return outcomes;
            }

            var updatedGraph = graph with
            {
                Revision = Math.Max(graph.Revision + 1, 1),
                GeneratedAt = graph.GeneratedAt,
                Resources = updatedResources
            };

            try
            {
                await graphStore.SaveAsync(updatedGraph, snapshot.Etag, cancellationToken).ConfigureAwait(false);
                foreach (var kv in perRequestOutcomes)
                {
                    outcomes[kv.Key] = kv.Value;
                }
                return outcomes;
            }
            catch (InvalidOperationException) when (attempt < MaxAttempts)
            {
                // Optimistic concurrency conflict: another writer beat us. Re-read
                // the snapshot and rebuild the patch. We retry once; if a second
                // attempt also fails the exception surfaces to the caller so the
                // apply step can record a failed outcome.
            }
        }

        return outcomes;
    }

    private static async Task<MigrationCatalogWriteOutcome> InsertRelationshipRowAsync(
        NpgsqlConnection connection,
        MigrationRelationshipApplyRequest request,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO honua.relationships (
                layer_id,
                relationship_id,
                name,
                related_layer_id,
                relationship_type,
                origin_foreign_key,
                destination_foreign_key,
                description
            )
            VALUES (@layerId, @relationshipId, @name, @relatedLayerId, @relationshipType,
                    @originForeignKey, @destinationForeignKey, NULL)
            ON CONFLICT (layer_id, relationship_id) DO NOTHING
            RETURNING relationship_id;
            """;

        // honua.relationships has CHECK constraints on relationship_id > 0 and
        // relationship_type ∈ {esriRelRoleOrigin, esriRelRoleDestination,
        // esriRelRoleAny}. Stable-hash the source identifier when the source did
        // not advertise an integer id so the row still satisfies the schema.
        var relationshipId = ResolveRelationshipId(request);
        var relationshipType = NormalizeRelationshipRole(request.Role);
        var name = string.IsNullOrWhiteSpace(request.Name)
            ? $"rel-{relationshipId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : request.Name!;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@layerId", request.OriginLayerId);
        command.Parameters.AddWithValue("@relationshipId", relationshipId);
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@relatedLayerId", request.RelatedLayerId);
        command.Parameters.AddWithValue("@relationshipType", relationshipType);
        command.Parameters.AddWithValue("@originForeignKey", request.OriginKeyField);
        command.Parameters.AddWithValue("@destinationForeignKey", request.DestinationKeyField);

        var inserted = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return inserted is null
            ? MigrationCatalogWriteOutcome.AlreadyExists
            : MigrationCatalogWriteOutcome.Created;
    }

    private static async Task<bool> ExistingRelationshipMatchesAsync(
        NpgsqlConnection connection,
        MigrationRelationshipApplyRequest request,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT related_layer_id, relationship_type, origin_foreign_key, destination_foreign_key, name
            FROM honua.relationships
            WHERE layer_id = @layerId AND relationship_id = @relationshipId;
            """;
        var relationshipId = ResolveRelationshipId(request);
        var expectedName = string.IsNullOrWhiteSpace(request.Name)
            ? $"rel-{relationshipId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : request.Name!;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@layerId", request.OriginLayerId);
        command.Parameters.AddWithValue("@relationshipId", relationshipId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            && reader.GetInt32(0) == request.RelatedLayerId
            && string.Equals(NormalizeRelationshipRole(reader.GetString(1)),
                NormalizeRelationshipRole(request.Role), StringComparison.Ordinal)
            && string.Equals(reader.GetString(2), request.OriginKeyField, StringComparison.Ordinal)
            && string.Equals(reader.GetString(3), request.DestinationKeyField, StringComparison.Ordinal)
            && string.Equals(reader.GetString(4), expectedName, StringComparison.Ordinal);
    }

    private static (MigrationCatalogWriteOutcome Outcome, string Message) CombineRelationshipOutcomes(
        GraphRelationshipOutcome? graphOutcome,
        MigrationCatalogWriteOutcome v1Outcome,
        bool graphRequested)
    {
        var v1Message = v1Outcome == MigrationCatalogWriteOutcome.Created
            ? "Inserted honua.relationships row."
            : "honua.relationships row already present.";

        if (!graphRequested)
        {
            return (
                v1Outcome,
                $"{v1Message} Metadata v2 graph write skipped (no graph store provided).");
        }

        if (graphOutcome is null)
        {
            return (
                MigrationCatalogWriteOutcome.AlreadyExists,
                $"{v1Message} Metadata v2 graph write skipped: no matching origin resource.");
        }

        var combinedOutcome = graphOutcome.Outcome == MigrationCatalogWriteOutcome.Created ||
                              v1Outcome == MigrationCatalogWriteOutcome.Created
            ? MigrationCatalogWriteOutcome.Created
            : MigrationCatalogWriteOutcome.AlreadyExists;

        return (combinedOutcome, $"{graphOutcome.Message} {v1Message}");
    }

    private static MetadataV2Relationship BuildRelationshipMetadata(
        MigrationRelationshipApplyRequest request,
        string relationshipId,
        int geoServicesRelationshipId)
    {
        return new MetadataV2Relationship
        {
            Id = relationshipId,
            Name = string.IsNullOrWhiteSpace(request.Name) ? relationshipId : request.Name!,
            RelatedResourceId = BuildResourceId(request.RelatedLayerId),
            Role = string.IsNullOrWhiteSpace(request.Role) ? "origin" : request.Role!,
            Cardinality = MapCardinalityToV2(request.Cardinality),
            OriginField = request.OriginKeyField,
            DestinationField = request.DestinationKeyField,
            GeoServicesRelationshipId = geoServicesRelationshipId,
            Composite = request.Composite
        };
    }

    private static ServiceRelationshipIdAllocator.RelationshipAllocationRequest BuildAllocationRequest(
        MigrationRelationshipApplyRequest request,
        string relationshipId)
        => new()
        {
            OriginResourceId = BuildResourceId(request.OriginLayerId),
            RelatedResourceId = BuildResourceId(request.RelatedLayerId),
            Role = string.IsNullOrWhiteSpace(request.Role) ? "origin" : request.Role!,
            OriginKeyField = request.OriginKeyField,
            DestinationKeyField = request.DestinationKeyField,
            CardinalityV2 = MapCardinalityToV2(request.Cardinality),
            Composite = request.Composite,
            PreferredId = request.GeoServicesRelationshipId ?? GeoServicesRelationshipId.StableHash(relationshipId)
        };

    internal static async Task<CompositeRelationshipPlan> ApplyPlannedCompositeRelationshipsAsync(
        IMetadataV2GraphStore graphStore,
        IReadOnlyList<MigrationRelationshipApplyRequest> requests,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var plan = PlanCompositeRelationships(snapshot.Graph, requests);
        if (!plan.Changed)
        {
            return plan;
        }

        try
        {
            await graphStore.SaveAsync(plan.Candidate, snapshot.Etag, cancellationToken).ConfigureAwait(false);
            return plan;
        }
        catch (InvalidOperationException)
        {
            // Another writer advanced the current snapshot. Rebuild the candidate
            // from the fresh graph instead of replaying the stale patch.
        }

        snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        plan = PlanCompositeRelationships(snapshot.Graph, requests);
        if (!plan.Changed)
        {
            return plan;
        }

        await graphStore.SaveAsync(plan.Candidate, snapshot.Etag, cancellationToken).ConfigureAwait(false);
        return plan;
    }

    internal static CompositeRelationshipPlan PlanCompositeRelationships(
        MetadataV2Graph graph,
        IReadOnlyList<MigrationRelationshipApplyRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(requests);

        var updated = graph.Resources.ToList();
        var indexById = updated
            .Select(static (resource, index) => (resource, index))
            .ToDictionary(item => item.resource.Metadata.Id, item => item.index, StringComparer.Ordinal);
        var idAllocator = new ServiceRelationshipIdAllocator(graph, updated);
        var accepted = new List<CompositeRelationshipDecision>();
        var rejected = new List<CompositeRelationshipDecision>();
        var staged = new Dictionary<int, List<MetadataV2Relationship>>();
        var stagedScopes = new HashSet<string>(StringComparer.Ordinal);
        var seenOnOrigin = new HashSet<string>(StringComparer.Ordinal);

        foreach (var request in requests)
        {
            if (!request.Composite)
            {
                rejected.Add(new CompositeRelationshipDecision(
                    request.SourceRelationshipId,
                    MigrationCatalogWriteOutcome.AlreadyExists,
                    "Only composite ownership requests belong in the composite relationship plan.",
                    Deferred: true,
                    OriginLayerId: request.OriginLayerId));
                continue;
            }

            var originResourceId = BuildResourceId(request.OriginLayerId);
            if (!indexById.TryGetValue(originResourceId, out var index))
            {
                rejected.Add(new CompositeRelationshipDecision(
                    request.SourceRelationshipId,
                    MigrationCatalogWriteOutcome.AlreadyExists,
                    $"Origin resource '{originResourceId}' is not in the Metadata v2 graph. Composite ownership was not rewritten as a simple relationship.",
                    Deferred: true,
                    OriginLayerId: request.OriginLayerId));
                continue;
            }

            // The same GSR relationship id is translated onto both ends. Duplicate
            // detection is per origin resource, so the reciprocal request is kept.
            var scope = RelationshipScope(request);
            if (!seenOnOrigin.Add(scope))
            {
                rejected.Add(new CompositeRelationshipDecision(
                    request.SourceRelationshipId,
                    MigrationCatalogWriteOutcome.AlreadyExists,
                    $"Relationship '{request.SourceRelationshipId}' is ambiguous in the composite batch and was not written.",
                    Deferred: true,
                    OriginLayerId: request.OriginLayerId));
                continue;
            }

            var relationshipId = BuildRelationshipId(request);
            var existing = updated[index].Relationships.FirstOrDefault(relationship =>
                string.Equals(relationship.Id, relationshipId, StringComparison.Ordinal));
            if (existing is not null)
            {
                var allocation = BuildAllocationRequest(request, relationshipId);
                if (RetainsCompositeOwnership((existing, request), allocation, idAllocator))
                {
                    accepted.Add(new CompositeRelationshipDecision(
                        request.SourceRelationshipId,
                        MigrationCatalogWriteOutcome.AlreadyExists,
                        $"Relationship '{relationshipId}' already retains composite ownership on '{originResourceId}'.",
                        Deferred: false,
                        OriginLayerId: request.OriginLayerId));
                }
                else
                {
                    rejected.Add(new CompositeRelationshipDecision(
                        request.SourceRelationshipId,
                        MigrationCatalogWriteOutcome.AlreadyExists,
                        $"Relationship '{relationshipId}' on '{originResourceId}' does not retain composite ownership, roles, and keys. It was left unchanged and was not rewritten as a simple relationship.",
                        Deferred: true,
                        OriginLayerId: request.OriginLayerId));
                }

                continue;
            }

            if (staged.TryGetValue(index, out var pending) && pending.Any(relationship =>
                    string.Equals(relationship.Id, relationshipId, StringComparison.Ordinal)))
            {
                rejected.Add(new CompositeRelationshipDecision(
                    request.SourceRelationshipId,
                    MigrationCatalogWriteOutcome.AlreadyExists,
                    $"Relationship '{relationshipId}' is ambiguous in the composite batch and was not written.",
                    Deferred: true,
                    OriginLayerId: request.OriginLayerId));
                continue;
            }

            if (!staged.TryGetValue(index, out var additions))
            {
                additions = [];
                staged[index] = additions;
            }

            var assignedId = idAllocator.Allocate(BuildAllocationRequest(request, relationshipId));
            additions.Add(BuildRelationshipMetadata(request, relationshipId, assignedId));
            stagedScopes.Add(scope);
            accepted.Add(new CompositeRelationshipDecision(
                request.SourceRelationshipId,
                MigrationCatalogWriteOutcome.Created,
                assignedId == request.GeoServicesRelationshipId
                    ? $"Appended composite relationship '{relationshipId}' to resource '{originResourceId}'."
                    : $"Appended composite relationship '{relationshipId}' (GeoServices id {assignedId}) to resource '{originResourceId}'.",
                Deferred: false,
                OriginLayerId: request.OriginLayerId));
        }

        if (staged.Count == 0)
        {
            return new CompositeRelationshipPlan(graph, Changed: false, accepted, rejected);
        }

        foreach (var (index, additions) in staged)
        {
            var origin = updated[index];
            updated[index] = origin with
            {
                Relationships = origin.Relationships.Concat(additions).ToArray()
            };
        }

        var candidate = graph with
        {
            Revision = Math.Max(graph.Revision + 1, 1),
            GeneratedAt = graph.GeneratedAt,
            Resources = updated
        };
        var beforeErrors = MetadataV2GraphValidator.Validate(graph).Errors.ToHashSet(StringComparer.Ordinal);
        var introduced = MetadataV2GraphValidator.Validate(candidate).Errors
            .Where(error => !beforeErrors.Contains(error))
            .ToArray();
        if (introduced.Length == 0)
        {
            return new CompositeRelationshipPlan(candidate, Changed: true, accepted, rejected);
        }

        var kept = new List<CompositeRelationshipDecision>();
        foreach (var decision in accepted)
        {
            if (!stagedScopes.Contains(RelationshipScope(decision.OriginLayerId, decision.SourceRelationshipId)))
            {
                kept.Add(decision);
                continue;
            }

            rejected.Add(new CompositeRelationshipDecision(
                decision.SourceRelationshipId,
                MigrationCatalogWriteOutcome.AlreadyExists,
                $"Composite relationship was not written because the candidate graph is invalid: {introduced[0]} Composite ownership was not rewritten as a simple relationship.",
                Deferred: true,
                OriginLayerId: decision.OriginLayerId));
        }

        return new CompositeRelationshipPlan(graph, Changed: false, kept, rejected);
    }

    private static bool RetainsCompositeOwnership(
        (MetadataV2Relationship Existing, MigrationRelationshipApplyRequest Request) pair,
        ServiceRelationshipIdAllocator.RelationshipAllocationRequest allocation,
        ServiceRelationshipIdAllocator idAllocator)
    {
        var (existing, request) = pair;
        if (!MatchesCompositeShape(existing, request))
        {
            return false;
        }

        return RetainsRequestedRelationshipId(existing, request, (allocation, idAllocator));
    }

    private static bool MatchesCompositeShape(MetadataV2Relationship existing, MigrationRelationshipApplyRequest request)
    {
        var role = NormalizeRelationshipRole(request.Role);
        if (!existing.Composite
            || !string.Equals(existing.RelatedResourceId, BuildResourceId(request.RelatedLayerId), StringComparison.Ordinal)
            || !string.Equals(existing.OriginField, request.OriginKeyField, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(existing.DestinationField, request.DestinationKeyField, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(NormalizeRelationshipRole(existing.Role), role, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(existing.Cardinality, MapCardinalityToV2(request.Cardinality), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(request.Name)
            || string.Equals(existing.Name, request.Name, StringComparison.Ordinal);
    }

    private static bool RetainsRequestedRelationshipId(
        MetadataV2Relationship existing,
        MigrationRelationshipApplyRequest request,
        (ServiceRelationshipIdAllocator.RelationshipAllocationRequest Allocation, ServiceRelationshipIdAllocator Allocator) ctx)
    {
        if (!request.GeoServicesRelationshipId.HasValue)
        {
            return true;
        }

        var requestedId = request.GeoServicesRelationshipId.Value;
        if (existing.GeoServicesRelationshipId is not { } existingId || existingId < 0)
        {
            return false;
        }

        if (ctx.Allocator.IsIdUsedByAnotherClass(ctx.Allocation, existingId))
        {
            return false;
        }

        // Accept a reallocated id only when the requested id is still held by another class.
        return existingId == requestedId || ctx.Allocator.IsIdUsedByAnotherClass(ctx.Allocation, requestedId);
    }

    private static string BuildRelationshipId(MigrationRelationshipApplyRequest request)
    {
        var idPart = request.GeoServicesRelationshipId.HasValue
            ? request.GeoServicesRelationshipId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : SanitizeRelationshipIdSuffix(request.SourceRelationshipId);
        return $"rel-{request.OriginLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{idPart}";
    }

    private static string BuildTargetRelationshipRef(MigrationRelationshipApplyRequest request)
        => BuildRelationshipId(request);

    private static string BuildResourceId(int layerId)
        => $"res-layer-{layerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static string MapCardinalityToV2(string normalizedCardinality)
    {
        return normalizedCardinality switch
        {
            "1:1" => "one-to-one",
            "1:N" => "one-to-many",
            "M:N" => "many-to-many",
            _ => "one-to-many"
        };
    }

    private static string NormalizeRelationshipRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return "esriRelRoleOrigin";
        }

        var trimmed = role.Trim();
        if (trimmed.Equals("origin", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("esriRelRoleOrigin", StringComparison.OrdinalIgnoreCase))
        {
            return "esriRelRoleOrigin";
        }
        if (trimmed.Equals("destination", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("esriRelRoleDestination", StringComparison.OrdinalIgnoreCase))
        {
            return "esriRelRoleDestination";
        }
        if (trimmed.Equals("any", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("esriRelRoleAny", StringComparison.OrdinalIgnoreCase))
        {
            return "esriRelRoleAny";
        }

        return "esriRelRoleOrigin";
    }

    internal static int ResolveRelationshipId(MigrationRelationshipApplyRequest request)
        => request.GeoServicesRelationshipId is int positiveId and > 0
            ? positiveId
            : DeriveStableRelationshipId(request.SourceRelationshipId);

    private static int DeriveStableRelationshipId(string sourceRelationshipId)
    {
        // honua.relationships CHECK requires relationship_id > 0; the FNV-1a 32-bit
        // hash gives us a deterministic positive integer when the source did not
        // advertise an integer relationship id.
        const uint Prime = 16777619;
        var hash = 2166136261u;
        foreach (var ch in sourceRelationshipId)
        {
            hash ^= ch;
            hash *= Prime;
        }

        var shifted = (int)(hash & 0x7FFFFFFFu);
        return shifted == 0 ? 1 : shifted;
    }

    private static string SanitizeRelationshipIdSuffix(string sourceRelationshipId)
    {
        var builder = new System.Text.StringBuilder(sourceRelationshipId.Length);
        foreach (var ch in sourceRelationshipId)
        {
            if (char.IsLetterOrDigit(ch))
            {
                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }
        var result = builder.ToString().Trim('-');
        return string.IsNullOrEmpty(result) ? "unknown" : result;
    }

    internal sealed record GraphRelationshipOutcome(MigrationCatalogWriteOutcome Outcome, string Message);

    internal readonly record struct CompositeRelationshipPlan(
        MetadataV2Graph Candidate,
        bool Changed,
        IReadOnlyList<CompositeRelationshipDecision> Accepted,
        IReadOnlyList<CompositeRelationshipDecision> Rejected);

    internal sealed record CompositeRelationshipDecision(
        string SourceRelationshipId,
        MigrationCatalogWriteOutcome Outcome,
        string Message,
        bool Deferred,
        int OriginLayerId);

    private static string RelationshipScope(int originLayerId, string sourceRelationshipId)
        => string.Concat(
            originLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "\u001f",
            sourceRelationshipId);

    private static string RelationshipScope(MigrationRelationshipApplyRequest request)
        => RelationshipScope(request.OriginLayerId, request.SourceRelationshipId);

    private static string OutcomeKey(MigrationRelationshipApplyRequest request)
        => request.Composite
            ? RelationshipScope(request)
            : request.SourceRelationshipId;

    private static MigrationRelationshipApplyRequest MatchCompositeRequest(
        List<MigrationRelationshipApplyRequest> requests,
        CompositeRelationshipDecision decision)
        => requests.First(candidate =>
            candidate.OriginLayerId == decision.OriginLayerId
            && string.Equals(candidate.SourceRelationshipId, decision.SourceRelationshipId, StringComparison.Ordinal));

    private static async Task<long> CountRowsAsync(NpgsqlConnection connection, string identifier, CancellationToken cancellationToken)
    {
        await using var countCmd = new NpgsqlCommand($"SELECT COUNT(*) FROM {identifier};", connection);
        var raw = await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return raw switch
        {
            long l => l,
            int i => i,
            _ => Convert.ToInt64(raw, System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    private static bool IsSafeIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        return identifier.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');
    }

    private static partial class Log
    {
        [LoggerMessage(7960, LogLevel.Information, "Migration catalog writer ensured {EntryKind} service '{ServiceName}' ({Outcome})")]
        public static partial void CatalogServicePersisted(ILogger logger, string entryKind, string serviceName, string outcome);

        [LoggerMessage(7961, LogLevel.Information, "Migration catalog writer ensured {DataSourceType} data source '{SourceId}' ({Outcome})")]
        public static partial void DataSourcePersisted(ILogger logger, string dataSourceType, string sourceId, string outcome);

        [LoggerMessage(7962, LogLevel.Information, "Migration feature copy completed: {SourceSchema}.{SourceTable} -> {TargetSchema}.{TargetTable} ({RowCount} rows)")]
        public static partial void FeatureCopyCompleted(ILogger logger, string sourceSchema, string sourceTable, string targetSchema, string targetTable, long rowCount);

        [LoggerMessage(7963, LogLevel.Information, "Migration feature copy already applied: {TargetSchema}.{TargetTable} present ({RowCount} rows)")]
        public static partial void FeatureCopyAlreadyApplied(ILogger logger, string targetSchema, string targetTable, long rowCount);

        [LoggerMessage(7964, LogLevel.Warning, "Migration feature copy source missing: {SourceSchema}.{SourceTable}")]
        public static partial void FeatureCopySourceMissing(ILogger logger, string sourceSchema, string sourceTable);

        [LoggerMessage(7940, LogLevel.Warning, "Migration feature copy target {TargetSchema}.{TargetTable} already holds data from a different source")]
        public static partial void FeatureCopyTargetHoldsOtherData(ILogger logger, string targetSchema, string targetTable);

        [LoggerMessage(7965, LogLevel.Information, "Migration catalog writer ensured {SourceFormat} style '{SourceId}' (disposition={Disposition}, {Outcome})")]
        public static partial void StylePersisted(ILogger logger, string sourceFormat, string sourceId, string disposition, string outcome);

        [LoggerMessage(7966, LogLevel.Information, "Migration catalog writer ensured relationships: created={Created}, already-exists={AlreadyExists}, v2-graph={GraphStatus}")]
        public static partial void RelationshipsPersisted(ILogger logger, int created, int alreadyExists, string graphStatus);
    }
}
