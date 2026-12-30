// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Raster;
using Honua.Db.Postgres.Features.SensorThings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal sealed partial class PostgresCoreSchemaGuard : IDatabaseSchemaGuard
{
    internal const string RasterTablesMigration =
        "Honua.Postgres.Migrations.001_CreateRasterTables.sql";
    internal const string RasterLayerStatisticsMigration =
        "Honua.Postgres.Migrations.003_CreateRasterLayerStatistics.sql";
    internal const string RasterLateProvisioningMigration =
        "Honua.Postgres.Migrations.005_CompleteLateRasterProvisioning.sql";
    internal const string RasterTileProvenanceMigration =
        "Honua.Postgres.Migrations.006_AddRasterTileRendererProvenance.sql";

    private static readonly string[] _metadataV2Tables =
    [
        "metadata_v2_snapshots",
        "metadata_v2_current",
        "metadata_v2_resources_idx",
        "metadata_v2_services_idx",
        "metadata_v2_publications_idx",
        "metadata_v2_storage_bindings_idx",
        "metadata_v2_connections_idx",
    ];

    private static readonly string[] _sensorThingsTables =
    [
        "sta_thing",
        "sta_sensor",
        "sta_observed_property",
        "sta_datastream",
        "sta_observation",
        "sta_observation_default",
    ];

    // Identifier sequences owned by the SensorThings id-sequence migration. They are
    // relkind 'S', not tables, so they are matched separately from _sensorThingsTables:
    // a deployment that has 059 but not the sequence migration must fail against the
    // sequence migration's identity, not 059's.
    private static readonly string[] _sensorThingsIdSequences =
    [
        "sta_thing_id_seq",
        "sta_sensor_id_seq",
        "sta_observed_property_id_seq",
        "sta_datastream_id_seq",
        "sta_observation_id_seq",
    ];

    private static readonly string[] _sensorThingsSensingTables =
    [
        "sta_location", "sta_historical_location", "sta_feature_of_interest", "sta_thing_location", "sta_historical_location_location",
        "sta_location_id_seq", "sta_historical_location_id_seq", "sta_feature_of_interest_id_seq",
    ];
    private static readonly (string Table, string Column)[] _sensorThingsSensingColumns =
    [
        ("sta_thing", "properties"), ("sta_sensor", "properties"), ("sta_sensor", "metadata_json"), ("sta_observed_property", "properties"),
        ("sta_datastream", "properties"), ("sta_datastream", "observed_area"),
        ("sta_observation", "result_json"), ("sta_observation", "phenomenon_time_end"),
        ("sta_observation", "datastream_reference_id"), ("sta_observation", "feature_of_interest_reference_id"),
        ("sta_observation", "valid_time"), ("sta_observation", "result_quality"), ("sta_observation", "parameters"),
        ("sta_location", "location"), ("sta_historical_location", "thing_id"), ("sta_historical_location", "time"),
        ("sta_feature_of_interest", "feature"), ("sta_thing_location", "location_id"), ("sta_historical_location_location", "location_id"),
    ];

    private static readonly string[] _metadataV2ReleasePackageTables =
    [
        "metadata_v2_release_packages",
    ];

    private static readonly (string Table, string Column)[] _rasterLayerStatisticsColumns =
    [
        ("raster_layer_statistics", "layer_id"),
        ("raster_layer_statistics", "merge_strategy"),
        ("raster_layer_statistics", "raster_signature"),
        ("raster_layer_statistics", "band_number"),
        ("raster_layer_statistics", "min_value"),
        ("raster_layer_statistics", "max_value"),
        ("raster_layer_statistics", "mean_value"),
        ("raster_layer_statistics", "std_dev"),
        ("raster_layer_statistics", "valid_pixel_count"),
        ("raster_layer_statistics", "nodata_pixel_count"),
        ("raster_layer_statistics", "computed_at"),
    ];

    private static readonly string[] _rasterOverviewsTables =
    [
        "raster_overviews",
    ];

    private static readonly (string Table, string Column)[] _rasterOverviewsColumns =
    [
        ("raster_overviews", "id"),
        ("raster_overviews", "raster_data_id"),
        ("raster_overviews", "overview_factor"),
        ("raster_overviews", "raster"),
        ("raster_overviews", "ground_resolution"),
        ("raster_overviews", "created_at"),
    ];

    private static readonly string[] _rasterOverviewsIndexes =
    [
        "raster_overviews_pkey",
        "raster_overviews_unique_factor",
        "idx_raster_overviews_raster_data_id",
        "idx_raster_overviews_lookup",
    ];

    private static readonly string[] _rasterFootprintsTables =
    [
        "raster_footprints",
    ];

    private static readonly (string Table, string Column)[] _rasterFootprintsColumns =
    [
        ("raster_footprints", "raster_data_id"),
        ("raster_footprints", "footprint"),
        ("raster_footprints", "seamline"),
        ("raster_footprints", "srid"),
        ("raster_footprints", "created_at"),
        ("raster_footprints", "updated_at"),
    ];

    private static readonly string[] _rasterFootprintsIndexes =
    [
        "raster_footprints_pkey",
        "idx_raster_footprints_footprint",
    ];

    private static readonly (string Table, string Column)[] _metadataV2Columns =
    [
        ("metadata_v2_snapshots", "environment"),
        ("metadata_v2_snapshots", "revision"),
        ("metadata_v2_snapshots", "schema_version"),
        ("metadata_v2_snapshots", "api_version"),
        ("metadata_v2_snapshots", "document"),
        ("metadata_v2_snapshots", "etag"),
        ("metadata_v2_snapshots", "generated_at"),
        ("metadata_v2_snapshots", "created_at"),
        ("metadata_v2_current", "environment"),
        ("metadata_v2_current", "revision"),
        ("metadata_v2_current", "etag"),
        ("metadata_v2_current", "activated_at"),
        ("metadata_v2_resources_idx", "environment"),
        ("metadata_v2_resources_idx", "revision"),
        ("metadata_v2_resources_idx", "resource_id"),
        ("metadata_v2_resources_idx", "name"),
        ("metadata_v2_resources_idx", "namespace"),
        ("metadata_v2_resources_idx", "type"),
        ("metadata_v2_resources_idx", "primary_storage_binding_id"),
        ("metadata_v2_services_idx", "environment"),
        ("metadata_v2_services_idx", "revision"),
        ("metadata_v2_services_idx", "service_id"),
        ("metadata_v2_services_idx", "name"),
        ("metadata_v2_services_idx", "service_type"),
        ("metadata_v2_services_idx", "route"),
        ("metadata_v2_publications_idx", "environment"),
        ("metadata_v2_publications_idx", "revision"),
        ("metadata_v2_publications_idx", "publication_id"),
        ("metadata_v2_publications_idx", "service_id"),
        ("metadata_v2_publications_idx", "resource_id"),
        ("metadata_v2_publications_idx", "storage_binding_id"),
        ("metadata_v2_publications_idx", "publication_type"),
        ("metadata_v2_publications_idx", "path"),
        ("metadata_v2_publications_idx", "layer_index"),
        ("metadata_v2_publications_idx", "service_local_id"),
        ("metadata_v2_storage_bindings_idx", "environment"),
        ("metadata_v2_storage_bindings_idx", "revision"),
        ("metadata_v2_storage_bindings_idx", "storage_binding_id"),
        ("metadata_v2_storage_bindings_idx", "resource_id"),
        ("metadata_v2_storage_bindings_idx", "connection_id"),
        ("metadata_v2_storage_bindings_idx", "storage_type"),
        ("metadata_v2_storage_bindings_idx", "locator"),
        ("metadata_v2_connections_idx", "environment"),
        ("metadata_v2_connections_idx", "revision"),
        ("metadata_v2_connections_idx", "connection_id"),
        ("metadata_v2_connections_idx", "name"),
        ("metadata_v2_connections_idx", "type"),
        ("metadata_v2_connections_idx", "provider"),
    ];

    private static readonly (string Table, string Column)[] _sensorThingsColumns =
    [
        ("sta_thing", "id"),
        ("sta_thing", "name"),
        ("sta_thing", "description"),
        ("sta_sensor", "id"),
        ("sta_sensor", "name"),
        ("sta_sensor", "description"),
        ("sta_sensor", "encoding_type"),
        ("sta_sensor", "metadata"),
        ("sta_observed_property", "id"),
        ("sta_observed_property", "name"),
        ("sta_observed_property", "definition"),
        ("sta_observed_property", "description"),
        ("sta_datastream", "id"),
        ("sta_datastream", "name"),
        ("sta_datastream", "description"),
        ("sta_datastream", "observation_type"),
        ("sta_datastream", "unit_name"),
        ("sta_datastream", "unit_symbol"),
        ("sta_datastream", "unit_definition"),
        ("sta_datastream", "thing_id"),
        ("sta_datastream", "sensor_id"),
        ("sta_datastream", "observed_property_id"),
        ("sta_observation", "id"),
        ("sta_observation", "datastream_id"),
        ("sta_observation", "phenomenon_time"),
        ("sta_observation", "result_time"),
        ("sta_observation", "result"),
        ("sta_observation", "feature_of_interest_id"),
        ("sta_observation_default", "id"),
        ("sta_observation_default", "datastream_id"),
        ("sta_observation_default", "phenomenon_time"),
        ("sta_observation_default", "result_time"),
        ("sta_observation_default", "result"),
        ("sta_observation_default", "feature_of_interest_id"),
    ];

    private const string ConfiguredFeatureStoreTable = "features";

    private static readonly string[] _initialSchemaTables =
    [
        "services",
        "layers",
        "service_layers",
        "layer_fields",
    ];

    private static readonly string[] _initialSchemaAndFeatureTables =
    [
        .. _initialSchemaTables,
        ConfiguredFeatureStoreTable,
    ];

    private static readonly (string Table, string Column)[] _initialSchemaColumns =
    [
        ("services", "service_name"),
        ("layers", "layer_id"),
        ("layers", "layer_name"),
        ("layers", "table_schema"),
        ("layers", "table_name"),
        ("layers", "geometry_type"),
        ("layers", "srid"),
        ("service_layers", "service_name"),
        ("service_layers", "layer_id"),
        ("service_layers", "layer_order"),
        ("layer_fields", "layer_id"),
        ("layer_fields", "field_name"),
        ("layer_fields", "field_type"),
        ("layer_fields", "field_order"),
        ("features", "objectid"),
        ("features", "layer_id"),
        ("features", "geometry"),
        ("features", "attributes"),
    ];

    private static readonly (string Table, string Column)[] _metadataV2ReleasePackageColumns =
    [
        ("metadata_v2_release_packages", "package_id"),
        ("metadata_v2_release_packages", "package_key"),
        ("metadata_v2_release_packages", "package_namespace"),
        ("metadata_v2_release_packages", "status"),
        ("metadata_v2_release_packages", "source_environment"),
        ("metadata_v2_release_packages", "source_revision"),
        ("metadata_v2_release_packages", "source_etag"),
        ("metadata_v2_release_packages", "target_environments"),
        ("metadata_v2_release_packages", "entries"),
        ("metadata_v2_release_packages", "package_metadata"),
        ("metadata_v2_release_packages", "created_by"),
        ("metadata_v2_release_packages", "created_at"),
        ("metadata_v2_release_packages", "updated_at"),
    ];

    private static readonly string[] _metadataV2Indexes =
    [
        "idx_metadata_v2_resources_name",
        "idx_metadata_v2_services_name",
        "idx_metadata_v2_publications_service",
        "idx_metadata_v2_publications_resource",
        "idx_metadata_v2_storage_bindings_resource",
    ];

    private static readonly string[] _sensorThingsIndexes =
    [
        "ix_sta_observation_time",
        "ix_sta_observation_datastream_time",
    ];

    private static readonly (string Table, string Column)[] _governedLineageColumns =
    [
        ("feature_change_outbox", "operation_instance_id"),
        ("feature_change_outbox", "correlation_id"),
        ("feature_change_outbox", "audit_id"),
        ("feature_change_outbox", "proposal_id"),
        ("feature_changes", "event_id"),
        ("feature_changes", "operation_instance_id"),
        ("feature_changes", "correlation_id"),
        ("feature_changes", "audit_id"),
        ("feature_changes", "proposal_id"),
        ("alert_events", "source_event_id"),
        ("alert_events", "job_id"),
        ("alert_events", "operation_instance_id"),
        ("alert_events", "correlation_id"),
        ("alert_events", "audit_id"),
        ("alert_events", "proposal_id"),
    ];

    private static readonly string[] _governedLineageTables =
    [
        "feature_change_outbox",
        "feature_changes",
        "alert_events",
    ];

    private static readonly string[] _governedLineageIndexes =
    [
        "ux_feature_changes_event_id",
    ];

    private static readonly string[] _metadataV2ReleasePackageIndexes =
    [
        "idx_metadata_v2_release_packages_key",
        "idx_metadata_v2_release_packages_created",
        "idx_metadata_v2_release_packages_status",
    ];

    private static readonly string[] _guardedIndexes =
    [
        "raster_layer_statistics_pkey",
        .. _rasterOverviewsIndexes,
        .. _rasterFootprintsIndexes,
        .. _metadataV2Indexes,
        .. _metadataV2ReleasePackageIndexes,
        .. _sensorThingsIndexes,
        .. _governedLineageIndexes,
    ];

    private static readonly string[] _rasterBaselineTables =
    [
        "raster_data",
        "raster_statistics",
        "raster_tiles",
    ];

    private static readonly string[] _guardedTables =
    [
        .. _metadataV2Tables,
        .. _metadataV2ReleasePackageTables,
        .. _sensorThingsTables,
        .. _sensorThingsIdSequences,
        .. _sensorThingsSensingTables,
        .. _governedLineageTables,
        .. _initialSchemaAndFeatureTables,
        "raster_layer_statistics",
        .. _rasterBaselineTables,
        .. _rasterOverviewsTables,
        .. _rasterFootprintsTables,
    ];

    private static readonly string[] _rasterTables =
    [
        "raster_layer_statistics",
        .. _rasterBaselineTables,
        .. _rasterOverviewsTables,
        .. _rasterFootprintsTables,
    ];

    private static readonly IReadOnlySet<string> _noReaderVerifiedMigrations = new HashSet<string>(StringComparer.Ordinal);
    private readonly string _schemaName;
    private readonly PostgresCoreSchemaMigrationManifest _migrations;
    private readonly Func<string, CancellationToken, ValueTask<NpgsqlConnection>>? _connectionFactory;

    public ILogger<PostgresCoreSchemaGuard>? Logger { get; init; }

    public PostgresCoreSchemaGuard(
        PostgresCoreSchemaMigrationManifest migrations,
        IConfiguration? configuration = null,
        Func<string, CancellationToken, ValueTask<NpgsqlConnection>>? connectionFactory = null)
    {
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
        _connectionFactory = connectionFactory;
        var configuredSchema = configuration?["Database:Schema"];
        _schemaName = string.IsNullOrWhiteSpace(configuredSchema)
            ? PostgresSchemaConfiguration.DefaultMetadataSchema
            : configuredSchema.Trim();

        _ = SchemaSearchPath.ValidateAndQuote(_schemaName);
    }

    public async Task VerifyAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        _ = new NpgsqlConnectionStringBuilder(connectionString);
        await using var connection = await CreateConnectionAsync(connectionString, cancellationToken).ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await VerifyAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<NpgsqlConnection> CreateConnectionAsync(
        string connectionString, CancellationToken cancellationToken)
    {
        if (_connectionFactory is null)
        {
            return new NpgsqlConnection(connectionString);
        }

        return await _connectionFactory(connectionString, cancellationToken).ConfigureAwait(false);
    }

    public Task VerifyAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default)
        => VerifyAsync(connection, _noReaderVerifiedMigrations, cancellationToken);

    public async Task VerifyAsync(
        DbConnection connection,
        IReadOnlySet<string> readerVerifiedMigrations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(readerVerifiedMigrations);
        await VerifyReaderCompatibilityAsync(connection, readerVerifiedMigrations, cancellationToken).ConfigureAwait(false);
        var state = await ReadStateAsync(connection, cancellationToken, resolveSensingAuthority: true).ConfigureAwait(false);

        if (_schemaName != PostgresSchemaConfiguration.DefaultMetadataSchema &&
            _migrations.ConfiguredRegistryAdoptionMigration is { } registryAdoption)
        {
            VerifyRequiredMigration(state, registryAdoption,
                ["services", "layers", "service_layers", "layer_fields"], [], []);
        }

        // The managed writer, the publish check and the attachment store address
        // <schema>.features, so serving under a configured schema needs the adopted table.
        if (_schemaName != PostgresSchemaConfiguration.DefaultMetadataSchema &&
            _migrations.ConfiguredFeatureStoreAdoptionMigration is { } featureStoreAdoption)
        {
            VerifyRequiredMigration(state, featureStoreAdoption, [ConfiguredFeatureStoreTable], [], []);
            await VerifyConfiguredFeatureStoreContractAsync(connection, featureStoreAdoption, cancellationToken)
                .ConfigureAwait(false);
        }

        if (_schemaName != PostgresSchemaConfiguration.DefaultMetadataSchema &&
            _migrations.ConfiguredFeatureStoreMetadataAdoptionMigration is { } featureStoreMetadataAdoption)
        {
            VerifyRequiredMigration(
                state,
                featureStoreMetadataAdoption,
                ["metadata_v2_snapshots", "metadata_v2_storage_bindings_idx"],
                [],
                []);
        }

        if (_schemaName != PostgresSchemaConfiguration.DefaultMetadataSchema &&
            _migrations.ConfiguredFeatureStoreGlobalIdSyncAdoptionMigration is { } globalIdSyncAdoption)
        {
            VerifyRequiredMigration(
                state,
                globalIdSyncAdoption,
                ["metadata_v2_snapshots", ConfiguredFeatureStoreTable],
                [],
                []);
        }

        if (state.RequiresRasterFloor)
        {
            VerifyRequiredRasterTablesMigration(state);
            VerifyRequiredMigration(
                state,
                RasterLayerStatisticsMigration,
                ["raster_layer_statistics"],
                _rasterLayerStatisticsColumns,
                ["raster_layer_statistics_pkey"]);
            VerifyRequiredExternalStorageMigration(state);
            VerifyRequiredLateRasterProvisioningMigration(state);
            VerifyRequiredMigration(
                state,
                RasterTileProvenanceMigration,
                ["raster_tiles"],
                [("raster_tiles", "renderer_version"), ("raster_tiles", "renderer_payload_sha256")],
                []);
            await VerifyRasterTileProvenanceColumnsAsync(connection, cancellationToken).ConfigureAwait(false);
            VerifyRequiredMigration(state, RasterSamplingSql.MigrationResourceName, [], [], []);
            await RasterSamplingSql.VerifyFunctionsAsync(connection, cancellationToken).ConfigureAwait(false);
            VerifyRequiredMigration(
                state,
                _migrations.RasterOverviewsMigration,
                _rasterOverviewsTables,
                _rasterOverviewsColumns,
                _rasterOverviewsIndexes);
            VerifyRequiredMigration(
                state,
                _migrations.RasterFootprintsMigration,
                _rasterFootprintsTables,
                _rasterFootprintsColumns,
                _rasterFootprintsIndexes);
        }

        VerifyRequiredMigration(
            state,
            _migrations.MetadataV2SnapshotMigration,
            _metadataV2Tables,
            _metadataV2Columns,
            _metadataV2Indexes);
        VerifyRequiredMigration(
            state,
            _migrations.MetadataV2ReleasePackagesMigration,
            _metadataV2ReleasePackageTables,
            _metadataV2ReleasePackageColumns,
            _metadataV2ReleasePackageIndexes);
        VerifyRequiredMigration(
            state,
            _migrations.SensorThingsMigration,
            _sensorThingsTables,
            _sensorThingsColumns,
            _sensorThingsIndexes);
        if (_migrations.InitialSchemaMigration is { } initialSchemaMigration)
        {
            VerifyRequiredMigration(
                state,
                initialSchemaMigration,
                _initialSchemaAndFeatureTables,
                _initialSchemaColumns,
                []);
        }
        VerifyRequiredMigration(
            state,
            _migrations.GovernedLineageMigration,
            _governedLineageTables,
            _governedLineageColumns,
            _governedLineageIndexes);
    }

    public Task VerifyConsistencyAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default)
        => VerifyConsistencyAsync(connection, _noReaderVerifiedMigrations, cancellationToken);

    public async Task VerifyConsistencyAsync(
        DbConnection connection,
        IReadOnlySet<string> readerVerifiedMigrations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(readerVerifiedMigrations);
        await VerifyReaderCompatibilityAsync(connection, readerVerifiedMigrations, cancellationToken).ConfigureAwait(false);
        var state = await ReadStateAsync(connection, cancellationToken, resolveSensingAuthority: true).ConfigureAwait(false);

        if (!state.JournalIsEmpty)
        {
            VerifyConsistency(state);
            return;
        }

        try
        {
            VerifyConsistency(state);
        }
        catch (DatabaseSchemaFloorException ex) when (ex.FailureKind == DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal)
        {
            // A database that has never been migrated but already holds migration-owned tables is
            // usually a fixture seeded before its first boot. Name every unjournaled family at once,
            // not just the first one in check order, and the explicit opt-in that adopts them.
            var others = DescribeUnjournaledFamilies(state)
                .Where(family => !string.Equals(family.Migration, ex.MigrationScript, StringComparison.Ordinal))
                .Select(family => $"{family.Migration} ({string.Join(", ", family.Present)})")
                .ToArray();
            var detail = ex.Detail;
            if (others.Length > 0)
            {
                detail += $" Other migration-owned tables without a journal row: {string.Join("; ", others)}.";
            }

            detail += " The migration journal is empty. If a seed created these tables before the first " +
                $"migration run, set {PostgresDatabaseMigrationRunner.AdoptSeededSchemaOnFirstMigrationKey}=true " +
                "so the pending migrations adopt them; the complete schema floor is still verified afterwards.";
            throw CreateFailure(ex.MigrationScript, ex.FailureKind, detail);
        }
    }

    public async Task VerifyFirstMigrationAdoptionAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var state = await ReadStateAsync(connection, cancellationToken).ConfigureAwait(false);

        // Adoption is scoped to a database that has never been migrated. Once any migration is
        // journaled, a migration-owned table without its journal row is ordinary divergence.
        if (!state.JournalIsEmpty)
        {
            state = await ReadStateAsync(connection, cancellationToken, resolveSensingAuthority: true).ConfigureAwait(false);
            VerifyConsistency(state);
            return;
        }

        // Compare the complete creation-time contract. CREATE TABLE IF NOT EXISTS does not
        // repair types, defaults, constraints or partitioning on an existing seed table.
        string? firstMigration = null;
        var incomplete = new List<string>();
        // Configured-schema migrations can move legacy honua tables forward. Validate both
        // locations before permitting those moves, including a seed in the legacy schema only.
        var schemas = _schemaName == PostgresSchemaConfiguration.DefaultMetadataSchema
            ? new[] { _schemaName }
            : new[] { _schemaName, PostgresSchemaConfiguration.DefaultMetadataSchema };
        foreach (var schema in schemas)
        {
            var definitions = await PostgresSeedSchemaContract.ReadAsync(connection, schema, cancellationToken)
                .ConfigureAwait(false);
            var postDropPayload = IsPostDropPayloadRasterData(definitions);
            foreach (var family in AdoptableFamilies(state))
            {
                foreach (var table in family.Tables)
                {
                    if (!definitions.ContainsKey((table, "table")))
                    {
                        continue;
                    }

                    var expected = PostgresSeedSchemaContract.Definitions
                        .Where(entry => entry.Key.Table == table)
                        .ToArray();
                    if (expected.Length == 0)
                    {
                        firstMigration ??= family.Migration;
                        incomplete.Add($"{family.Migration} (no adoption definition for {table})");
                        continue;
                    }

                    var missing = expected
                        // Standalone indexes absent from a seed are created by the pending scripts.
                        // Existing names, however, must have the canonical definition.
                        .Where(entry => !entry.Key.Property.StartsWith("index ", StringComparison.Ordinal) ||
                            definitions.Keys.Any(key => key.Property == entry.Key.Property))
                        .Where(entry => !RasterBaselineEntryMatches(entry, definitions, postDropPayload))
                        .Select(entry => $"{entry.Key.Property.Split(' ', 2)[0]} {table}." +
                            entry.Key.Property[(entry.Key.Property.IndexOf(' ') + 1)..])
                        .ToArray();
                    if (missing.Length > 0)
                    {
                        firstMigration ??= family.Migration;
                        incomplete.Add($"{family.Migration} ({string.Join(", ", missing)})");
                    }
                }
            }
        }

        if (firstMigration is not null)
        {
            throw CreateFailure(
                firstMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal,
                $"migration adoption candidate(s) are incomplete: {string.Join("; ", incomplete)}.");
        }
    }

    public async Task<string?> TryAdoptMatchingRasterBaselineAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Skip-migrations serving cannot run the pending provider script. When the baseline tables
        // already match that script's creation contract, record the journal receipt only. A missing
        // or partial raster schema stays a floor failure.
        // The adoption lock is a session advisory lock. Unpooled, so closing the connection ends
        // the session instead of returning an RDS Proxy-pinned connection to the pool.
        await using var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await TryAcquireRasterAdoptionLockAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var state = await ReadStateAsync(connection, cancellationToken).ConfigureAwait(false);
            if (state.JournalIsEmpty
                || state.IsApplied(RasterTablesMigration)
                || state.MissingRasterBaselineTables().Count > 0)
            {
                return null;
            }

            if (!await RasterBaselineMatchesCreationContractAsync(connection, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO public.schema_versions (scriptname, applied)
                SELECT @script, CURRENT_TIMESTAMP
                WHERE NOT EXISTS (
                    SELECT 1 FROM public.schema_versions WHERE scriptname = @script)
                """;
            var script = insert.CreateParameter();
            script.ParameterName = "script";
            script.Value = RasterTablesMigration;
            insert.Parameters.Add(script);
            var wrote = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return wrote > 0 ? RasterTablesMigration : null;
        }
        finally
        {
            await ReleaseRasterAdoptionLockAsync(connection).ConfigureAwait(false);
        }
    }

    private static readonly HashSet<string> _postDropPayloadOmittedRasterDataItems = new(StringComparer.Ordinal)
    {
        "column raster",
        "index idx_raster_data_envelope",
        "index idx_raster_data_raster_gist",
    };

    private static readonly Dictionary<string, string> _postDropPayloadStoredRasterDataColumns = new(StringComparer.Ordinal)
    {
        ["column width"] = """["integer", false, "", "", null, null]""",
        ["column height"] = """["integer", false, "", "", null, null]""",
        ["column band_count"] = """["integer", false, "", "", null, null]""",
        ["column pixel_type"] = """["character varying(10)", false, "", "", null, "\"default\""]""",
        ["column srid"] = """["integer", false, "", "", null, null]""",
    };

    private async Task<bool> RasterBaselineMatchesCreationContractAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        // Same creation-time contract the seed adoption uses. Later columns and indexes may exist;
        // every column, constraint, sequence, table property, and index the baseline script creates
        // must already match, because this path does not execute the script to repair them.
        var definitions = await PostgresSeedSchemaContract.ReadAsync(connection, _schemaName, cancellationToken)
            .ConfigureAwait(false);
        var postDropPayload = IsPostDropPayloadRasterData(definitions);
        foreach (var table in _rasterBaselineTables)
        {
            if (!definitions.ContainsKey((table, "table")))
            {
                return false;
            }

            foreach (var entry in PostgresSeedSchemaContract.Definitions.Where(candidate => candidate.Key.Table == table))
            {
                if (!RasterBaselineEntryMatches(entry, definitions, postDropPayload))
                {
                    return false;
                }
            }
        }

        // The baseline script also creates honua.update_updated_at() and
        // trg_raster_data_updated_at. Those are not in the table inventory. Adopting
        // without them journals the script, so DbUp never repairs a stale updated_at.
        return await RasterBaselineMaintainsUpdatedAtAsync(connection, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsPostDropPayloadRasterData(Dictionary<(string Table, string Property), string> definitions)
        => !definitions.ContainsKey(("raster_data", "column raster"))
            && definitions.ContainsKey(("raster_data", "column convex_hull"))
            && definitions.ContainsKey(("raster_data", "column envelope"))
            && definitions.ContainsKey(("raster_data", "index idx_raster_data_convex_hull"))
            && definitions.ContainsKey(("raster_data", "index idx_raster_data_envelope_geom"));

    private static bool RasterBaselineEntryMatches(
        KeyValuePair<(string Table, string Property), string> entry,
        Dictionary<(string Table, string Property), string> definitions,
        bool postDropPayload)
    {
        if (postDropPayload && entry.Key.Table == "raster_data")
        {
            if (_postDropPayloadOmittedRasterDataItems.Contains(entry.Key.Property))
            {
                return true;
            }

            if (_postDropPayloadStoredRasterDataColumns.TryGetValue(entry.Key.Property, out var expectedStored))
            {
                return definitions.TryGetValue(entry.Key, out var actualStored) && actualStored == expectedStored;
            }
        }

        return definitions.TryGetValue(entry.Key, out var actual) && actual == entry.Value;
    }

    private async Task<bool> RasterBaselineMaintainsUpdatedAtAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM pg_proc AS procedure
                JOIN pg_namespace AS ns ON ns.oid = procedure.pronamespace
                WHERE ns.nspname = @schema AND procedure.proname = 'update_updated_at')
            AND EXISTS (
                SELECT 1
                FROM pg_trigger AS trigger
                JOIN pg_class AS relation ON relation.oid = trigger.tgrelid
                JOIN pg_namespace AS ns ON ns.oid = relation.relnamespace
                WHERE ns.nspname = @schema
                  AND relation.relname = 'raster_data'
                  AND trigger.tgname = 'trg_raster_data_updated_at'
                  AND NOT trigger.tgisinternal)
            """;
        var schema = command.CreateParameter();
        schema.ParameterName = "schema";
        schema.Value = _schemaName;
        command.Parameters.Add(schema);
        var found = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return found is true;
    }

    private static async Task<bool> TryAcquireRasterAdoptionLockAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@lock_key);", connection);
        _ = command.Parameters.AddWithValue("lock_key", PostgresDatabaseMigrationRunner.MigrationLockKey);
        return (bool?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false;
    }

    internal static readonly TimeSpan RasterAdoptionUnlockTimeout = TimeSpan.FromSeconds(5);

    internal async Task ReleaseRasterAdoptionLockAsync(NpgsqlConnection connection)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RasterAdoptionUnlockTimeout);
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@lock_key);", connection)
            {
                CommandTimeout = (int)RasterAdoptionUnlockTimeout.TotalSeconds
            };
            _ = command.Parameters.AddWithValue("lock_key", PostgresDatabaseMigrationRunner.MigrationLockKey);
            _ = await command.ExecuteScalarAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Logger is not null)
            {
                LogRasterAdoptionUnlockFailed(Logger, ex);
            }
        }
    }

    [LoggerMessage(EventId = 8699, Level = LogLevel.Warning, Message = "Failed to release raster adoption advisory lock.")]
    private static partial void LogRasterAdoptionUnlockFailed(ILogger logger, Exception exception);

    private IEnumerable<(string Migration, string[] Tables)> AdoptableFamilies(
        SchemaState state)
    {
        if (state.RequiresRasterFloor)
        {
            yield return (RasterTablesMigration, ["raster_data", "raster_statistics", "raster_tiles"]);
            yield return (_migrations.RasterOverviewsMigration, _rasterOverviewsTables);
            yield return (_migrations.RasterFootprintsMigration, _rasterFootprintsTables);
        }

        yield return (RasterLayerStatisticsMigration, ["raster_layer_statistics"]);
        yield return (_migrations.MetadataV2SnapshotMigration, _metadataV2Tables);
        yield return (_migrations.MetadataV2ReleasePackagesMigration, _metadataV2ReleasePackageTables);
        yield return (_migrations.SensorThingsMigration, _sensorThingsTables);
        if (_migrations.InitialSchemaMigration is { } initialSchemaMigration)
        {
            yield return (initialSchemaMigration, [.. _initialSchemaTables, "features"]);
        }
    }

    private IEnumerable<(string Migration, string[] Present)> DescribeUnjournaledFamilies(SchemaState state)
        => AdoptableFamilies(state)
            .Where(family => !state.IsApplied(family.Migration))
            .Select(family => (family.Migration, Present: family.Tables.Where(state.Tables.Contains).ToArray()))
            .Where(family => family.Present.Length > 0);

    private async Task VerifyReaderCompatibilityAsync(
        DbConnection connection,
        IReadOnlySet<string> readerVerifiedMigrations,
        CancellationToken cancellationToken)
    {
        if (_migrations.KnownMigrationNames is not { } known)
        {
            return;
        }

        await using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT to_regclass('public.schema_versions') IS NOT NULL";
        if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
        {
            return;
        }

        var unknown = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT scriptname FROM public.schema_versions ORDER BY scriptname";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.GetString(0);
                // The migration runner may hand over entries it has already qualified.
                if (!known.Contains(name) && !readerVerifiedMigrations.Contains(name))
                {
                    unknown.Add(name);
                }
            }
        }

        if (unknown.Count == 0)
        {
            return;
        }

        // Read-only qualification through the recorded forward-compatibility declarations, the same
        // check the migration runner applies. This is the HONUA_SKIP_MIGRATIONS=true and
        // degraded-start path: it never applies or records anything. Without the declaration table
        // every unknown entry is refused exactly as before.
        await PostgresReaderCompatibilityJournal.QualifyAsync(
            connection, unknown, new MigrationReader(ReaderSchema(known), known), cancellationToken).ConfigureAwait(false);
    }

    // The reader's own schema is its highest application migration; provider-root numbering is
    // independent and never raises it.
    private int ReaderSchema(IReadOnlySet<string> known)
        => MigrationReaderCompatibility.ReaderSchemaOf(known.Where(name =>
            name.StartsWith(_migrations.ApplicationMigrationAssemblyName + ".", StringComparison.Ordinal)));

    private void VerifyConsistency(SchemaState state)
    {
        if (state.RequiresRasterFloor)
        {
            var canAwaitLateRasterProvisioning = !state.IsApplied(RasterLateProvisioningMigration);
            VerifyExclusiveMigrationConsistency(
                state,
                _migrations.RasterOverviewsMigration,
                _rasterOverviewsTables,
                _rasterOverviewsColumns,
                _rasterOverviewsIndexes,
                state.CanAwaitConfiguredSchemaAdoption || canAwaitLateRasterProvisioning);
            VerifyExclusiveMigrationConsistency(
                state,
                _migrations.RasterFootprintsMigration,
                _rasterFootprintsTables,
                _rasterFootprintsColumns,
                _rasterFootprintsIndexes,
                state.CanAwaitConfiguredSchemaAdoption || canAwaitLateRasterProvisioning);
            VerifyLateRasterProvisioningConsistency(state);
        }

        VerifyRasterLayerStatisticsConsistency(state);
        VerifyExclusiveMigrationConsistency(
            state,
            _migrations.MetadataV2SnapshotMigration,
            _metadataV2Tables,
            _metadataV2Columns,
            _metadataV2Indexes,
            state.CanAwaitConfiguredSchemaAdoption);
        VerifyExclusiveMigrationConsistency(
            state,
            _migrations.MetadataV2ReleasePackagesMigration,
            _metadataV2ReleasePackageTables,
            _metadataV2ReleasePackageColumns,
            _metadataV2ReleasePackageIndexes,
            state.CanAwaitConfiguredSchemaAdoption);
        VerifyExclusiveMigrationConsistency(
            state,
            _migrations.SensorThingsMigration,
            _sensorThingsTables,
            _sensorThingsColumns,
            _sensorThingsIndexes,
            state.CanAwaitConfiguredSchemaAdoption);
        if (_migrations.InitialSchemaMigration is { } initialSchemaMigration)
        {
            VerifyExclusiveMigrationConsistency(
                state,
                initialSchemaMigration,
                _initialSchemaAndFeatureTables,
                _initialSchemaColumns,
                [],
                state.CanAwaitConfiguredSchemaAdoption);
        }

        // Migration 055 was deliberately a no-op when raster support had not been provisioned.
        // Once any provider-baseline table exists, however, a journal row claiming 055 must
        // agree with the complete baseline and physical storage policy. Absence of the journal
        // row is a normal pending migration: provider migration 001 establishes the same storage
        // policy before 055 journals it.
        if (state.IsApplied(_migrations.RasterExternalStorageMigration) && state.HasAnyRasterBaselineTable)
        {
            var missingTables = state.MissingRasterBaselineTables();
            if (missingTables.Count > 0)
            {
                throw CreateFailure(
                    _migrations.RasterExternalStorageMigration,
                    DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                    $"journal claims the migration is applied, but required raster table(s) are absent: {string.Join(", ", missingTables)}.");
            }

            var missingEffects = state.MissingExternalStorageEffects();
            if (missingEffects.Count > 0)
            {
                throw CreateFailure(
                    _migrations.RasterExternalStorageMigration,
                    DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                    $"journal claims the migration is applied, but EXTERNAL storage is absent for {string.Join(", ", missingEffects)}.");
            }
        }
    }

    public async Task VerifyRequirementAsync(
        DbConnection connection,
        DatabaseSchemaRequirement requirement,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var state = await ReadStateAsync(connection, cancellationToken,
            resolveSensingAuthority: requirement == DatabaseSchemaRequirement.SensorThings).ConfigureAwait(false);

        var (migration, requiredTables, requiredColumns, requiredIndexes) = requirement switch
        {
            DatabaseSchemaRequirement.RasterLayerStatistics =>
                (RasterLayerStatisticsMigration, new[] { "raster_layer_statistics" }, _rasterLayerStatisticsColumns, new[] { "raster_layer_statistics_pkey" }),
            DatabaseSchemaRequirement.MetadataV2Snapshot =>
                (_migrations.MetadataV2SnapshotMigration, _metadataV2Tables, _metadataV2Columns, _metadataV2Indexes),
            DatabaseSchemaRequirement.MetadataV2ReleasePackages =>
                (_migrations.MetadataV2ReleasePackagesMigration, _metadataV2ReleasePackageTables, _metadataV2ReleasePackageColumns, _metadataV2ReleasePackageIndexes),
            DatabaseSchemaRequirement.SensorThings =>
                (_migrations.SensorThingsMigration, _sensorThingsTables, _sensorThingsColumns, _sensorThingsIndexes),
            DatabaseSchemaRequirement.RasterExternalStorage =>
                (_migrations.RasterExternalStorageMigration, Array.Empty<string>(), Array.Empty<(string, string)>(), Array.Empty<string>()),
            _ => throw new ArgumentOutOfRangeException(nameof(requirement), requirement, null),
        };

        if (!state.IsApplied(migration))
        {
            var kind = requiredTables.Any(state.Tables.Contains)
                ? DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
                : DatabaseSchemaFloorFailureKind.MigrationNotApplied;
            var detail = "the required numbered migration is not recorded in public.schema_versions.";
            if (requirement == DatabaseSchemaRequirement.RasterLayerStatistics && state.IsAwaitingRasterProviderRoot)
            {
                // The request path never migrates. Name the one action that does, so a late
                // postgis_raster enablement is not mistaken for unrecoverable divergence.
                detail += " postgis_raster is installed but the raster provider migrations have not run yet; " +
                    "restart the server (or run the migrations) to apply them.";
            }

            throw CreateFailure(migration, kind, detail);
        }

        if (requirement == DatabaseSchemaRequirement.SensorThings &&
            _migrations.SensorThingsIdSequencesMigration is { } idSequencesMigration)
        {
            // Ingest allocates @iot.ids from these sequences. Without them every insert
            // fails on the NOT NULL id column, so the floor has to name the migration that
            // creates them rather than let the write path report a constraint violation.
            if (!state.IsApplied(idSequencesMigration))
            {
                throw CreateFailure(
                    idSequencesMigration,
                    _sensorThingsIdSequences.Any(state.Tables.Contains)
                        ? DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
                        : DatabaseSchemaFloorFailureKind.MigrationNotApplied,
                    "the required numbered migration is not recorded in public.schema_versions.");
            }

            var missingSequences = _sensorThingsIdSequences
                .Where(sequence => !state.Tables.Contains(sequence))
                .ToArray();
            if (missingSequences.Length > 0)
            {
                throw CreateFailure(
                    idSequencesMigration,
                    DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                    $"required identifier sequence(s) are absent from schema '{_schemaName}': {string.Join(", ", missingSequences)}.");
            }
        }

        if (requirement == DatabaseSchemaRequirement.SensorThings && _migrations.SensorThingsSensingMigration is { } sensingMigration)
        {
            if (!state.IsApplied(sensingMigration))
                throw CreateFailure(sensingMigration, DatabaseSchemaFloorFailureKind.MigrationNotApplied, "the full sensing schema migration is not recorded in public.schema_versions.");
            var missing = _sensorThingsSensingTables.Where(table => !state.Tables.Contains(table)).ToArray();
            if (missing.Length > 0)
                throw CreateFailure(sensingMigration, DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema, $"required sensing tables or sequences are absent: {string.Join(", ", missing)}.");
            var missingColumns = _sensorThingsSensingColumns.Where(column => !state.Columns.Contains(column)).ToArray();
            if (missingColumns.Length > 0)
                throw CreateFailure(sensingMigration, DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema, $"required sensing columns are absent: {string.Join(", ", missingColumns.Select(c => c.Table + "." + c.Column))}.");
        }

        if (requirement == DatabaseSchemaRequirement.RasterExternalStorage)
        {
            var missingTables = state.MissingRasterBaselineTables();
            if (missingTables.Count > 0)
            {
                throw CreateFailure(
                    migration,
                    DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                    $"required raster table(s) are absent: {string.Join(", ", missingTables)}.");
            }

            var missingEffects = state.MissingExternalStorageEffects();
            if (missingEffects.Count > 0)
            {
                throw CreateFailure(
                    migration,
                    DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                    $"EXTERNAL storage is absent for {string.Join(", ", missingEffects)}.");
            }

            VerifyRequiredLateRasterProvisioningMigration(state);
            return;
        }

        var missingObjects = FindMissingPhysicalState(state, requiredTables, requiredColumns, requiredIndexes);
        if (missingObjects.Length > 0)
        {
            throw CreateFailure(
                migration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"required physical object(s) are absent from schema '{_schemaName}': {string.Join(", ", missingObjects)}.");
        }
    }

    private async Task VerifyConfiguredFeatureStoreContractAsync(
        DbConnection connection,
        string migration,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) = 6
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
            WHERE n.nspname = @schema AND c.relname = 'features' AND c.relkind = 'r'
              AND a.attnum > 0 AND NOT a.attisdropped
              AND CASE a.attname
                WHEN 'objectid' THEN a.atttypid = 'bigint'::regtype AND a.attnotnull
                    AND EXISTS (
                        SELECT 1
                        FROM pg_catalog.pg_depend ownership
                        JOIN pg_catalog.pg_class seq ON seq.oid = ownership.objid AND seq.relkind = 'S'
                        WHERE ownership.classid = 'pg_catalog.pg_class'::regclass AND ownership.objsubid = 0
                          AND ownership.refclassid = 'pg_catalog.pg_class'::regclass
                          AND ownership.refobjid = c.oid AND ownership.refobjsubid = a.attnum
                          AND ((a.attidentity <> '' AND ownership.deptype = 'i')
                            OR (ownership.deptype = 'a'
                              AND pg_catalog.pg_get_expr(d.adbin, d.adrelid)
                                  ~ '^(pg_catalog[.])?nextval[(]''([^'']|'''')+''::regclass[)]$'
                              AND EXISTS (
                                  SELECT 1 FROM pg_catalog.pg_depend default_reference
                                  WHERE default_reference.classid = 'pg_catalog.pg_attrdef'::regclass
                                    AND default_reference.objid = d.oid AND default_reference.objsubid = 0
                                    AND default_reference.refclassid = 'pg_catalog.pg_class'::regclass
                                    AND default_reference.refobjid = seq.oid AND default_reference.refobjsubid = 0
                                    AND default_reference.deptype = 'n'))))
                    AND EXISTS (
                        SELECT 1 FROM pg_catalog.pg_index i
                        WHERE i.indrelid = c.oid AND i.indisprimary AND i.indisvalid
                          AND i.indnkeyatts = 1 AND i.indkey[0] = a.attnum)
                WHEN 'layer_id' THEN a.atttypid = 'integer'::regtype
                WHEN 'geometry' THEN a.atttypid = (
                    SELECT t.oid FROM pg_catalog.pg_type t
                    JOIN pg_catalog.pg_extension e ON e.extnamespace = t.typnamespace
                    WHERE e.extname = 'postgis' AND t.typname = 'geometry')
                WHEN 'attributes' THEN a.atttypid = 'jsonb'::regtype
                WHEN 'created_at' THEN a.atttypid = 'timestamptz'::regtype
                WHEN 'updated_at' THEN a.atttypid = 'timestamptz'::regtype
                ELSE FALSE
              END;
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "schema";
        parameter.Value = _schemaName;
        command.Parameters.Add(parameter);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
        {
            throw CreateFailure(
                migration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"'{_schemaName}.features' is incompatible with the managed feature store contract.");
        }
    }

    private async Task VerifyRasterTileProvenanceColumnsAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*) = 2 AND COALESCE(bool_and(CASE a.attname
                WHEN 'renderer_version' THEN a.atttypid = 'integer'::regtype
                    AND a.attnotnull AND COALESCE(pg_get_expr(d.adbin, d.adrelid) = '0', FALSE)
                WHEN 'renderer_payload_sha256' THEN a.atttypid = 'bytea'::regtype
                    AND NOT a.attnotnull AND d.adbin IS NULL
                ELSE FALSE END), FALSE)
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = c.oid AND d.adnum = a.attnum
            CROSS JOIN LATERAL (
                SELECT CASE WHEN a.attname = 'objectid'
                    THEN pg_catalog.pg_get_serial_sequence(format('%I.%I', n.nspname, c.relname), 'objectid')::regclass
                END AS owned_sequence
            ) object_id
            WHERE n.nspname = @schema AND c.relname = 'raster_tiles'
              AND a.attnum > 0 AND NOT a.attisdropped
              AND a.attname IN ('renderer_version', 'renderer_payload_sha256');
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "schema";
        parameter.Value = _schemaName;
        command.Parameters.Add(parameter);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
        {
            throw CreateFailure(
                RasterTileProvenanceMigration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                "raster_tiles provenance requires renderer_version integer NOT NULL DEFAULT 0 " +
                "and renderer_payload_sha256 nullable bytea without a default; the recorded migration's column contract differs.");
        }
    }

    private static void VerifyRequiredMigration(
        SchemaState state,
        string migration,
        string[] requiredTables,
        (string Table, string Column)[] requiredColumns,
        string[] requiredIndexes)
    {
        if (!state.IsApplied(migration))
        {
            var present = requiredTables.Where(state.Tables.Contains).ToArray();
            var kind = present.Length > 0
                ? DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
                : DatabaseSchemaFloorFailureKind.MigrationNotApplied;
            var detail = present.Length > 0
                ? $"migration-owned table(s) exist without a journal row: {string.Join(", ", present)}."
                : "the required numbered migration is not recorded in public.schema_versions.";
            throw CreateFailure(migration, kind, detail);
        }

        var missing = FindMissingPhysicalState(state, requiredTables, requiredColumns, requiredIndexes);
        if (missing.Length > 0)
        {
            throw CreateFailure(
                migration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"journal claims the migration is applied, but required physical object(s) are absent: {string.Join(", ", missing)}.");
        }
    }

    private void VerifyRequiredExternalStorageMigration(SchemaState state)
    {
        if (!state.IsApplied(_migrations.RasterExternalStorageMigration))
        {
            throw CreateFailure(
                _migrations.RasterExternalStorageMigration,
                DatabaseSchemaFloorFailureKind.MigrationNotApplied,
                "the required numbered migration is not recorded in public.schema_versions.");
        }

        var missingTables = state.MissingRasterBaselineTables();
        if (missingTables.Count > 0)
        {
            throw CreateFailure(
                _migrations.RasterExternalStorageMigration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"journal claims the migration is applied, but required raster table(s) are absent: {string.Join(", ", missingTables)}.");
        }

        var missingEffects = state.MissingExternalStorageEffects();
        if (missingEffects.Count > 0)
        {
            throw CreateFailure(
                _migrations.RasterExternalStorageMigration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"journal claims the migration is applied, but EXTERNAL storage is absent for {string.Join(", ", missingEffects)}.");
        }
    }

    private static void VerifyRequiredLateRasterProvisioningMigration(SchemaState state)
    {
        VerifyRequiredMigration(
            state,
            RasterLateProvisioningMigration,
            [.. _rasterOverviewsTables, .. _rasterFootprintsTables],
            [.. _rasterOverviewsColumns, .. _rasterFootprintsColumns],
            [.. _rasterOverviewsIndexes, .. _rasterFootprintsIndexes]);

        if (state.MissingOverviewExternalStorageEffect)
        {
            throw CreateFailure(
                RasterLateProvisioningMigration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"journal claims the migration is applied, but EXTERNAL storage is absent for {state.SchemaName}.raster_overviews.raster.");
        }
    }

    private static void VerifyLateRasterProvisioningConsistency(SchemaState state)
    {
        if (state.IsApplied(RasterLateProvisioningMigration))
        {
            if (state.CanAwaitConfiguredSchemaAdoption &&
                !_rasterOverviewsTables.Concat(_rasterFootprintsTables).Any(state.Tables.Contains))
            {
                return;
            }

            VerifyRequiredLateRasterProvisioningMigration(state);
            return;
        }

        // Migration 063/064 may already own either complete table: both were intentionally
        // journaled as no-ops while raster was disabled. Migration 005 adopts those complete
        // objects into its provider receipt and creates only the missing tables. It cannot
        // safely repair a malformed object hidden behind CREATE TABLE IF NOT EXISTS.
        VerifyPendingLateRasterTable(
            state,
            _rasterOverviewsTables,
            _rasterOverviewsColumns,
            _rasterOverviewsIndexes);
        VerifyPendingLateRasterTable(
            state,
            _rasterFootprintsTables,
            _rasterFootprintsColumns,
            _rasterFootprintsIndexes);

        if (state.Tables.Contains("raster_overviews") && state.MissingOverviewExternalStorageEffect)
        {
            throw CreateFailure(
                RasterLateProvisioningMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal,
                $"migration adoption candidate is incomplete: EXTERNAL storage is absent for {state.SchemaName}.raster_overviews.raster.");
        }
    }

    private static void VerifyRasterLayerStatisticsConsistency(SchemaState state)
    {
        string[] requiredTables = ["raster_layer_statistics"];
        string[] requiredIndexes = ["raster_layer_statistics_pkey"];

        // The runner discovers the provider root only once postgis_raster is installed, so a
        // deployment that enables the extension after its first boot has not run migration 003
        // yet. A table created in the meantime by infrastructure or a fixture seed is
        // adopted by that pending CREATE TABLE IF NOT EXISTS, which journals it, and the
        // post-upgrade VerifyAsync then requires the receipt. The adoption cannot repair a
        // malformed object hidden behind IF NOT EXISTS, and once the provider root is journaled
        // a missing 003 row is ordinary divergence again.
        if (state.IsAwaitingRasterProviderRoot &&
            !state.IsApplied(RasterLayerStatisticsMigration) &&
            requiredTables.Any(state.Tables.Contains))
        {
            var missing = FindMissingPhysicalState(
                state,
                requiredTables,
                _rasterLayerStatisticsColumns,
                requiredIndexes);
            if (missing.Length > 0)
            {
                throw CreateFailure(
                    RasterLayerStatisticsMigration,
                    DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal,
                    $"migration adoption candidate is incomplete: {string.Join(", ", missing)}.");
            }

            return;
        }

        VerifyExclusiveMigrationConsistency(
            state,
            RasterLayerStatisticsMigration,
            requiredTables,
            _rasterLayerStatisticsColumns,
            requiredIndexes,
            state.CanAwaitConfiguredSchemaAdoption);
    }

    private static void VerifyPendingLateRasterTable(
        SchemaState state,
        string[] requiredTables,
        (string Table, string Column)[] requiredColumns,
        string[] requiredIndexes)
    {
        if (!requiredTables.Any(state.Tables.Contains))
        {
            return;
        }

        var missing = FindMissingPhysicalState(state, requiredTables, requiredColumns, requiredIndexes);
        if (missing.Length > 0)
        {
            throw CreateFailure(
                RasterLateProvisioningMigration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal,
                $"migration adoption candidate is incomplete: {string.Join(", ", missing)}.");
        }
    }

    private static void VerifyRequiredRasterTablesMigration(SchemaState state)
    {
        if (!state.IsApplied(RasterTablesMigration))
        {
            var kind = state.HasAnyRasterBaselineTable
                ? DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal
                : DatabaseSchemaFloorFailureKind.MigrationNotApplied;
            throw CreateFailure(
                RasterTablesMigration,
                kind,
                "the raster provider baseline migration is not recorded in public.schema_versions.");
        }

        var missingTables = state.MissingRasterBaselineTables();
        if (missingTables.Count > 0)
        {
            throw CreateFailure(
                RasterTablesMigration,
                DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                $"journal claims the provider baseline is applied, but required raster table(s) are absent: {string.Join(", ", missingTables)}.");
        }
    }

    private static void VerifyExclusiveMigrationConsistency(
        SchemaState state,
        string migration,
        string[] requiredTables,
        (string Table, string Column)[] requiredColumns,
        string[] requiredIndexes,
        bool allowCompletelyMissingUntilConfiguredSchemaAdoption = false)
    {
        var present = requiredTables.Where(state.Tables.Contains).ToArray();
        var applied = state.IsApplied(migration);

        if (applied)
        {
            var missing = FindMissingPhysicalState(state, requiredTables, requiredColumns, requiredIndexes);
            if (missing.Length > 0)
            {
                if (allowCompletelyMissingUntilConfiguredSchemaAdoption && present.Length == 0)
                {
                    return;
                }

                throw CreateFailure(
                    migration,
                    DatabaseSchemaFloorFailureKind.JournalClaimsMissingSchema,
                    $"journal claims the migration is applied, but required physical object(s) are absent: {string.Join(", ", missing)}.");
            }
        }

        if (!applied && present.Length > 0)
        {
            throw CreateFailure(
                migration,
                DatabaseSchemaFloorFailureKind.SchemaExistsWithoutJournal,
                $"migration-owned table(s) exist without a journal row: {string.Join(", ", present)}.");
        }
    }

    private static string[] FindMissingPhysicalState(
        SchemaState state,
        string[] requiredTables,
        (string Table, string Column)[] requiredColumns,
        string[] requiredIndexes)
    {
        var missingTables = requiredTables
            .Where(table => !state.Tables.Contains(table))
            .Select(table => $"table {table}");
        var missingColumns = requiredColumns
            .Where(column => !state.Columns.Contains(column))
            .Select(column => $"column {column.Table}.{column.Column}");
        var missingIndexes = requiredIndexes
            .Where(index => !state.Indexes.Contains(index))
            .Select(index => $"index {index}");
        return missingTables
            .Concat(missingColumns)
            .Concat(missingIndexes)
            .ToArray();
    }

    private async Task<SchemaState> ReadStateAsync(DbConnection connection, CancellationToken cancellationToken,
        bool resolveSensingAuthority = false)
    {
        var appliedScripts = new HashSet<string>(StringComparer.Ordinal);
        await using (var journalCommand = connection.CreateCommand())
        {
            journalCommand.CommandText = """
                SELECT scriptname
                FROM public.schema_versions
                """;
            try
            {
                await using var reader = await journalCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    appliedScripts.Add(reader.GetString(0));
                }
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // A genuinely fresh database has neither a journal nor guarded migration objects.
                // The consistency checks below distinguish that from unjournaled partial schema.
            }
        }

        var sensingSchema = resolveSensingAuthority && _migrations.SensorThingsSensingMigration is { } sensingMigration
            ? await PostgresSensorThingsSchema.ResolveAsync(connection, _schemaName, appliedScripts.Contains(sensingMigration), sensingMigration,
                cancellationToken: cancellationToken).ConfigureAwait(false)
            : _schemaName;

        var hasPostGisRaster = false;
        await using (var extensionCommand = connection.CreateCommand())
        {
            extensionCommand.CommandText = """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_catalog.pg_extension
                    WHERE extname = 'postgis_raster')
                """;
            hasPostGisRaster = (bool)(
                await extensionCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
        }

        var tables = new HashSet<string>(StringComparer.Ordinal);
        var columns = new HashSet<(string Table, string Column)>();
        var indexes = new HashSet<string>(StringComparer.Ordinal);
        var storage = new Dictionary<(string Table, string Column), char>();
        await using (var schemaCommand = connection.CreateCommand())
        {
            schemaCommand.CommandText = """
                SELECT c.relname, a.attname, a.attstorage
                FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                LEFT JOIN pg_catalog.pg_attribute a
                  ON a.attrelid = c.oid
                 AND a.attnum > 0
                 AND NOT a.attisdropped
                WHERE (
                    (n.nspname = @schema AND c.relname <> ALL(@sensing_objects)
                        AND (NOT @legacy_registry OR c.relname <> ALL(@initial_schema_tables)) AND (
                        @schema = @canonical_schema OR
                        (c.relname <> ALL(@lineage_tables) AND c.relname <> ALL(@lineage_indexes))))
                    OR
                    (n.nspname = @sensing_schema AND c.relname = ANY(@sensing_objects))
                    OR
                    (n.nspname = @canonical_schema AND
                        (c.relname = ANY(@lineage_tables) OR c.relname = ANY(@lineage_indexes) OR
                         (@legacy_registry AND c.relname = ANY(@initial_schema_tables)) OR
                         (@legacy_feature_store AND c.relname = 'features')))
                )
                  AND (c.relname = ANY(@tables) OR c.relname = ANY(@indexes))
                  AND c.relkind IN ('r', 'p', 'i', 'I', 'S')
                """;
            var schemaParameter = schemaCommand.CreateParameter();
            schemaParameter.ParameterName = "schema";
            schemaParameter.Value = _schemaName;
            schemaCommand.Parameters.Add(schemaParameter);

            schemaCommand.Parameters.Add(new NpgsqlParameter("sensing_schema", sensingSchema));
            schemaCommand.Parameters.Add(new NpgsqlParameter("sensing_objects", NpgsqlDbType.Array | NpgsqlDbType.Text)
            {
                Value = PostgresSensorThingsSchema.SensingObjects
            });

            var canonicalSchemaParameter = schemaCommand.CreateParameter();
            canonicalSchemaParameter.ParameterName = "canonical_schema";
            canonicalSchemaParameter.Value = PostgresSchemaConfiguration.DefaultMetadataSchema;
            schemaCommand.Parameters.Add(canonicalSchemaParameter);

            schemaCommand.Parameters.Add(new NpgsqlParameter("legacy_registry",
                _migrations.ConfiguredRegistryAdoptionMigration is not { } registryAdoption ||
                !appliedScripts.Contains(registryAdoption)));

            schemaCommand.Parameters.Add(new NpgsqlParameter("legacy_feature_store",
                _schemaName != PostgresSchemaConfiguration.DefaultMetadataSchema &&
                (_migrations.ConfiguredFeatureStoreAdoptionMigration is not { } featureStoreAdoption ||
                 !appliedScripts.Contains(featureStoreAdoption))));

            var initialSchemaTablesParameter = schemaCommand.CreateParameter();
            initialSchemaTablesParameter.ParameterName = "initial_schema_tables";
            initialSchemaTablesParameter.Value = _initialSchemaTables;
            if (initialSchemaTablesParameter is NpgsqlParameter npgsqlInitialSchemaTablesParameter)
            {
                npgsqlInitialSchemaTablesParameter.NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
            }
            schemaCommand.Parameters.Add(initialSchemaTablesParameter);

            var tablesParameter = schemaCommand.CreateParameter();
            tablesParameter.ParameterName = "tables";
            tablesParameter.Value = _guardedTables;
            if (tablesParameter is NpgsqlParameter npgsqlTablesParameter)
            {
                npgsqlTablesParameter.NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
            }
            schemaCommand.Parameters.Add(tablesParameter);

            var indexesParameter = schemaCommand.CreateParameter();
            indexesParameter.ParameterName = "indexes";
            indexesParameter.Value = _guardedIndexes;
            if (indexesParameter is NpgsqlParameter npgsqlIndexesParameter)
            {
                npgsqlIndexesParameter.NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
            }
            schemaCommand.Parameters.Add(indexesParameter);

            var lineageTablesParameter = schemaCommand.CreateParameter();
            lineageTablesParameter.ParameterName = "lineage_tables";
            lineageTablesParameter.Value = _governedLineageTables;
            if (lineageTablesParameter is NpgsqlParameter npgsqlLineageTablesParameter)
            {
                npgsqlLineageTablesParameter.NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
            }
            schemaCommand.Parameters.Add(lineageTablesParameter);

            var lineageIndexesParameter = schemaCommand.CreateParameter();
            lineageIndexesParameter.ParameterName = "lineage_indexes";
            lineageIndexesParameter.Value = _governedLineageIndexes;
            if (lineageIndexesParameter is NpgsqlParameter npgsqlLineageIndexesParameter)
            {
                npgsqlLineageIndexesParameter.NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text;
            }
            schemaCommand.Parameters.Add(lineageIndexesParameter);

            await using var reader = await schemaCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var table = reader.GetString(0);
                if (_guardedIndexes.Contains(table, StringComparer.Ordinal))
                {
                    indexes.Add(table);
                    continue;
                }

                tables.Add(table);
                if (!reader.IsDBNull(1))
                {
                    var column = reader.GetString(1);
                    columns.Add((table, column));
                    if ((table == "raster_data" && column == "raster") ||
                        (table == "raster_tiles" && column == "tile_data") ||
                        (table == "raster_overviews" && column == "raster"))
                    {
                        storage[(table, column)] = reader.GetFieldValue<char>(2);
                    }
                }
            }
        }

        return new SchemaState(
            appliedScripts,
            tables,
            columns,
            indexes,
            storage,
            _schemaName,
            hasPostGisRaster,
            _migrations.ConfiguredSchemaAdoptionMigration);
    }

    private static DatabaseSchemaFloorException CreateFailure(
        string migration,
        DatabaseSchemaFloorFailureKind kind,
        string detail)
        => new(migration, kind, detail);

    private sealed record SchemaState(
        HashSet<string> AppliedScripts,
        HashSet<string> Tables,
        HashSet<(string Table, string Column)> Columns,
        HashSet<string> Indexes,
        Dictionary<(string Table, string Column), char> Storage,
        string SchemaName,
        bool HasPostGisRaster,
        string ConfiguredSchemaAdoptionMigration)
    {
        public bool HasAnyRasterBaselineTable => _rasterBaselineTables.Any(Tables.Contains);

        public bool MissingOverviewExternalStorageEffect =>
            Tables.Contains("raster_overviews") &&
            (!Storage.TryGetValue(("raster_overviews", "raster"), out var storageKind) || storageKind != 'e');

        public bool RequiresRasterFloor =>
            HasPostGisRaster ||
            IsApplied(RasterTablesMigration) ||
            IsApplied(RasterLayerStatisticsMigration) ||
            _rasterTables.Any(Tables.Contains);

        public bool IsAwaitingRasterProviderRoot =>
            HasPostGisRaster && !IsApplied(RasterTablesMigration);

        public bool CanAwaitConfiguredSchemaAdoption =>
            !string.Equals(SchemaName, PostgresSchemaConfiguration.DefaultMetadataSchema, StringComparison.Ordinal) &&
            !IsApplied(ConfiguredSchemaAdoptionMigration);

        public bool IsApplied(string migration) => AppliedScripts.Contains(migration);

        public bool JournalIsEmpty => AppliedScripts.Count == 0;

        public List<string> MissingRasterBaselineTables()
            => _rasterBaselineTables
                .Where(table => !Tables.Contains(table))
                .Select(table => $"{SchemaName}.{table}")
                .ToList();

        public List<string> MissingExternalStorageEffects()
        {
            var missing = new List<string>();
            if (!IsApplied(RasterBlockSql.DropPayloadMigrationResourceName) && Columns.Contains(("raster_data", "raster")))
            {
                AddMissing("raster_data", "raster", missing);
            }

            AddMissing("raster_tiles", "tile_data", missing);
            return missing;
        }

        private void AddMissing(string table, string column, List<string> missing)
        {
            if (Tables.Contains(table) &&
                (!Storage.TryGetValue((table, column), out var storageKind) || storageKind != 'e'))
            {
                missing.Add($"{SchemaName}.{table}.{column}");
            }
        }
    }
}
