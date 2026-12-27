// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Scene;

internal sealed class PostgresSceneDatasetRegistry : ISceneDatasetRegistry, ISceneRegistrationService
{
    private const string DatasetTypeHostedTiles = "hosted_tiles";
    private const string DatasetTypeTerrain = "terrain";
    private const string DatasetTypeBuilding = "building";
    private const string DatasetTypePointCloud = "point_cloud";
    private const string StatusActive = "active";
    private const string StatusInactive = "inactive";
    private const string StatusValidationFailed = "validation_failed";

    private static readonly Action<ILogger, string, Guid, Exception?> _logRegistered =
        LoggerMessage.Define<string, Guid>(LogLevel.Information, new EventId(4500, nameof(_logRegistered)),
            "Registered scene dataset '{SceneId}' ({DatasetId})");

    private static readonly Action<ILogger, string, Exception?> _logRegisterDuplicate =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(4501, nameof(_logRegisterDuplicate)),
            "Failed to register scene dataset '{SceneId}' — slug or name already exists");

    private static readonly Action<ILogger, string, Exception?> _logRegisterFailed =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(4502, nameof(_logRegisterFailed)),
            "Failed to register scene dataset '{SceneId}'");

    private static readonly Action<ILogger, Guid, Exception?> _logGetFailed =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(4503, nameof(_logGetFailed)),
            "Failed to retrieve scene dataset {DatasetId}");

    private static readonly Action<ILogger, string, Exception?> _logGetBySceneIdFailed =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(4504, nameof(_logGetBySceneIdFailed)),
            "Failed to retrieve scene dataset by id '{SceneId}'");

    private static readonly Action<ILogger, int, bool, Exception?> _logListed =
        LoggerMessage.Define<int, bool>(LogLevel.Debug, new EventId(4505, nameof(_logListed)),
            "Listed {Count} scene datasets (includeInactive={IncludeInactive})");

    private static readonly Action<ILogger, Exception?> _logListFailed =
        LoggerMessage.Define(LogLevel.Error, new EventId(4506, nameof(_logListFailed)),
            "Failed to list scene datasets");

    private static readonly Action<ILogger, Guid, int, Exception?> _logUpdated =
        LoggerMessage.Define<Guid, int>(LogLevel.Information, new EventId(4507, nameof(_logUpdated)),
            "Updated scene dataset {DatasetId} (revision {Revision})");

    private static readonly Action<ILogger, Guid, Exception?> _logUpdateFailed =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(4508, nameof(_logUpdateFailed)),
            "Failed to update scene dataset {DatasetId}");

    private static readonly Action<ILogger, Guid, Exception?> _logDeactivated =
        LoggerMessage.Define<Guid>(LogLevel.Information, new EventId(4509, nameof(_logDeactivated)),
            "Deactivated scene dataset {DatasetId}");

    private static readonly Action<ILogger, Guid, Exception?> _logDeactivateFailed =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(4510, nameof(_logDeactivateFailed)),
            "Failed to deactivate scene dataset {DatasetId}");

    private static readonly Action<ILogger, string, Exception?> _logFindFailed =
        LoggerMessage.Define<string>(LogLevel.Error, new EventId(4511, nameof(_logFindFailed)),
            "Failed to look up scene dataset for serving by id '{SceneId}'");

    private const string SelectColumns = """
        dataset_id, id, name, description, asset_root, tileset_file_name, dataset_type,
        extent_xmin, extent_ymin, extent_xmax, extent_ymax, crs,
        cache_max_age_seconds, cache_no_store, edition_gate, requires_auth, is_public,
        allowed_roles, status, validation_message, revision, created_at, created_by, updated_at,
        asset_storage_prefix, serving_format, content_kind, extent_zmin, extent_zmax, source_layer_id
        """;

    // Raised by the scene_datasets trigger that guards storage the reclaim sweep has claimed.
    private const string ReclaimedStorageState = "HS409";

    private readonly IPrimaryDatabaseConnectionProvider _connectionProvider;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<PostgresSceneDatasetRegistry> _logger;

    public PostgresSceneDatasetRegistry(
        IPrimaryDatabaseConnectionProvider connectionProvider,
        IHostEnvironment environment,
        ILogger<PostgresSceneDatasetRegistry> logger)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async ValueTask<SceneDataset?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var sql = $"""
            SELECT {SelectColumns}
            FROM honua.scene_datasets
            WHERE id = @id AND status = '{StatusActive}'
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@id", id));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ProjectToServing(MapRow(reader))
                : null;
        }
        catch (Exception ex)
        {
            _logFindFailed(_logger, id, ex);
            throw;
        }
    }

    public async Task<SceneDatasetRecord> RegisterAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var dbRecord = record with
        {
            DatasetId = record.DatasetId == Guid.Empty ? Guid.NewGuid() : record.DatasetId,
            CreatedAt = record.CreatedAt == default ? DateTimeOffset.UtcNow : record.CreatedAt,
            Revision = record.Revision <= 0 ? 1 : record.Revision,
            Status = record.Status,
            CachePolicy = record.CachePolicy ?? SceneCachePolicy.Default
        };

        const string sql = """
            INSERT INTO honua.scene_datasets (
                dataset_id, id, name, description, asset_root, tileset_file_name, dataset_type,
                extent_xmin, extent_ymin, extent_xmax, extent_ymax, crs,
                cache_max_age_seconds, cache_no_store, edition_gate, requires_auth, is_public,
                allowed_roles, status, validation_message, revision, created_at, created_by, updated_at,
                asset_storage_prefix, serving_format, content_kind, extent_zmin, extent_zmax, source_layer_id
            ) VALUES (
                @dataset_id, @id, @name, @description, @asset_root, @tileset_file_name, @dataset_type,
                @extent_xmin, @extent_ymin, @extent_xmax, @extent_ymax, @crs,
                @cache_max_age_seconds, @cache_no_store, @edition_gate, @requires_auth, @is_public,
                @allowed_roles, @status, @validation_message, @revision, @created_at, @created_by, @updated_at,
                @asset_storage_prefix, @serving_format, @content_kind, @extent_zmin, @extent_zmax, @source_layer_id
            )
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            AddRecordParameters(command, dbRecord);

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            _logRegistered(_logger, dbRecord.Id, dbRecord.DatasetId, null);
            return dbRecord;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            _logRegisterDuplicate(_logger, dbRecord.Id, ex);
            throw new SceneDatasetAlreadyExistsException(
                $"A scene dataset with this id or name already exists.", ex);
        }
        catch (PostgresException ex) when (ex.SqlState == ReclaimedStorageState)
        {
            throw ReclaimedStorage(ex);
        }
        catch (SceneDatasetAlreadyExistsException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logRegisterFailed(_logger, dbRecord.Id, ex);
            throw;
        }
    }

    public async Task<SceneDatasetRecord?> GetAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {SelectColumns}
            FROM honua.scene_datasets
            WHERE dataset_id = @dataset_id
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@dataset_id", datasetId));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? MapRow(reader)
                : null;
        }
        catch (Exception ex)
        {
            _logGetFailed(_logger, datasetId, ex);
            throw;
        }
    }

    public async Task<SceneDatasetRecord?> GetBySceneIdAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var sql = $"""
            SELECT {SelectColumns}
            FROM honua.scene_datasets
            WHERE id = @id
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@id", id));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? MapRow(reader)
                : null;
        }
        catch (Exception ex)
        {
            _logGetBySceneIdFailed(_logger, id, ex);
            throw;
        }
    }

    public async Task<IReadOnlyList<SceneDatasetRecord>> ListAsync(bool includeInactive = false, CancellationToken cancellationToken = default)
    {
        var sql = includeInactive
            ? $"SELECT {SelectColumns} FROM honua.scene_datasets ORDER BY created_at DESC"
            : $"SELECT {SelectColumns} FROM honua.scene_datasets WHERE status = '{StatusActive}' ORDER BY created_at DESC";

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var results = new List<SceneDatasetRecord>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                results.Add(MapRow(reader));
            }

            _logListed(_logger, results.Count, includeInactive, null);
            return results;
        }
        catch (Exception ex)
        {
            _logListFailed(_logger, ex);
            throw;
        }
    }

    public async Task<SceneDatasetRecord> UpdateAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        const string sql = """
            UPDATE honua.scene_datasets SET
                name                  = @name,
                description           = @description,
                asset_root            = @asset_root,
                asset_storage_prefix  = @asset_storage_prefix,
                tileset_file_name     = @tileset_file_name,
                dataset_type          = @dataset_type,
                serving_format        = @serving_format,
                content_kind          = @content_kind,
                extent_xmin           = @extent_xmin,
                extent_ymin           = @extent_ymin,
                extent_xmax           = @extent_xmax,
                extent_ymax           = @extent_ymax,
                extent_zmin           = @extent_zmin,
                extent_zmax           = @extent_zmax,
                crs                   = @crs,
                source_layer_id       = @source_layer_id,
                cache_max_age_seconds = @cache_max_age_seconds,
                cache_no_store        = @cache_no_store,
                edition_gate          = @edition_gate,
                requires_auth         = @requires_auth,
                is_public             = @is_public,
                allowed_roles         = @allowed_roles,
                status                = @status,
                validation_message    = @validation_message,
                revision              = revision + 1,
                updated_at            = NOW()
            WHERE dataset_id = @dataset_id
              AND revision = @expected_revision
            RETURNING revision
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            var newRevision = await ExecuteRevisionCheckedUpdateAsync(new RevisionCheckedUpdate(connection, sql, record), cancellationToken)
                .ConfigureAwait(false);
            _logUpdated(_logger, record.DatasetId, newRevision, null);
            return record with { Revision = newRevision, UpdatedAt = DateTimeOffset.UtcNow };
        }
        catch (PostgresException ex) when (ex.SqlState == ReclaimedStorageState)
        {
            throw ReclaimedStorage(ex);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new SceneDatasetAlreadyExistsException(
                "A scene dataset with this name already exists.", ex);
        }
        catch (Exception ex) when (ex is not SceneDatasetAlreadyExistsException
                                   and not SceneDatasetConcurrencyException
                                   and not InvalidOperationException)
        {
            _logUpdateFailed(_logger, record.DatasetId, ex);
            throw;
        }
    }

    private readonly record struct RevisionCheckedUpdate(
        DbConnection Connection,
        string Sql,
        SceneDatasetRecord Record);

    private static async Task<int> ExecuteRevisionCheckedUpdateAsync(
        RevisionCheckedUpdate update,
        CancellationToken cancellationToken)
    {
        var (connection, sql, record) = update;
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddRecordParameters(command, record, includeInsertOnly: false);
        command.Parameters.Add(new NpgsqlParameter("@expected_revision", record.Revision));

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return reader.GetInt32(0);
            }
        }

        await using var existsCommand = connection.CreateCommand();
        existsCommand.CommandText = "SELECT EXISTS (SELECT 1 FROM honua.scene_datasets WHERE dataset_id = @dataset_id)";
        existsCommand.Parameters.Add(new NpgsqlParameter("@dataset_id", record.DatasetId));
        if (await existsCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            throw new SceneDatasetConcurrencyException(
                $"Scene dataset {record.DatasetId} was modified concurrently (expected revision {record.Revision}).");
        }

        throw new InvalidOperationException($"Scene dataset {record.DatasetId} not found for update.");
    }

    private static SceneStorageReclaimedException ReclaimedStorage(PostgresException exception)
        => new("The stored output this scene names has been deleted; publish the scene again.", exception);

    public async Task<bool> DeactivateAsync(Guid datasetId, CancellationToken cancellationToken = default)
    {
        var sql = $"""
            UPDATE honua.scene_datasets
            SET status = '{StatusInactive}', revision = revision + 1, updated_at = NOW()
            WHERE dataset_id = @dataset_id AND status <> '{StatusInactive}'
            """;

        try
        {
            await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new NpgsqlParameter("@dataset_id", datasetId));

            var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rows <= 0)
            {
                return false;
            }

            _logDeactivated(_logger, datasetId, null);
            return true;
        }
        catch (Exception ex)
        {
            _logDeactivateFailed(_logger, datasetId, ex);
            throw;
        }
    }

    internal SceneDataset ProjectToServing(SceneDatasetRecord record)
    {
        return new SceneDataset
        {
            Id = record.Id,
            Name = record.Name,
            DatasetId = record.DatasetId,
            Description = record.Description,
            AssetRoot = CanonicalizeAssetRoot(record.AssetRoot),
            AssetStoragePrefix = record.AssetStoragePrefix,
            TilesetFileName = record.TilesetFileName,
            ServingFormat = SceneServingProjection.ResolveServingFormat(record),
            ContentKind = SceneServingProjection.ResolveContentKind(record),
            AccessPolicy = SceneServingProjection.ToAccessPolicy(record),
            CachePolicy = record.CachePolicy,
            EditionGate = record.EditionGate
        };
    }

    private string CanonicalizeAssetRoot(string assetRoot)
    {
        // Path.Combine is only reached when assetRoot is not rooted (the ternary's other branch
        // handles the rooted case directly), so it cannot silently drop ContentRootPath here.
        var rooted = Path.IsPathRooted(assetRoot)
            ? assetRoot
            : Path.Join(_environment.ContentRootPath, assetRoot);

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(rooted));
    }

    private static SceneDatasetRecord MapRow(DbDataReader reader)
    {
        var datasetId = reader.GetGuid(0);
        var id = reader.GetString(1);
        var name = reader.GetString(2);
        var description = reader.IsDBNull(3) ? null : reader.GetString(3);
        var assetRoot = reader.GetString(4);
        var tilesetFileName = reader.GetString(5);
        var datasetType = ParseDatasetType(reader.GetString(6));

        SceneExtent? extent = null;
        if (!reader.IsDBNull(7))
        {
            extent = new SceneExtent(
                reader.GetDouble(7),
                reader.GetDouble(8),
                reader.GetDouble(9),
                reader.GetDouble(10),
                reader.IsDBNull(27) ? null : reader.GetDouble(27),
                reader.IsDBNull(28) ? null : reader.GetDouble(28));
        }

        var crs = reader.IsDBNull(11) ? null : reader.GetString(11);
        var cacheMaxAge = reader.GetInt32(12);
        var cacheNoStore = reader.GetBoolean(13);
        var editionGate = reader.IsDBNull(14) ? null : reader.GetString(14);
        var requiresAuth = reader.GetBoolean(15);
        var isPublic = reader.GetBoolean(16);

        IReadOnlyList<string>? allowedRoles = null;
        if (!reader.IsDBNull(17))
        {
            allowedRoles = (string[])reader.GetValue(17);
        }

        var status = ParseStatus(reader.GetString(18));
        var validationMessage = reader.IsDBNull(19) ? null : reader.GetString(19);
        var revision = reader.GetInt32(20);
        var createdAt = reader.GetFieldValue<DateTimeOffset>(21);
        var createdBy = reader.GetString(22);
        var updatedAt = reader.IsDBNull(23) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(23);
        var assetStoragePrefix = reader.IsDBNull(24) ? null : reader.GetString(24);
        SceneServingFormat? servingFormat = !reader.IsDBNull(25)
            && SceneServingProjection.TryParseServingFormat(reader.GetString(25), out var parsedFormat)
            ? parsedFormat
            : null;
        SceneContentKind? contentKind = !reader.IsDBNull(26)
            && SceneServingProjection.TryParseContentKind(reader.GetString(26), out var parsedKind)
            ? parsedKind
            : null;
        var sourceLayerId = reader.IsDBNull(29) ? null : reader.GetString(29);

        return new SceneDatasetRecord
        {
            DatasetId = datasetId,
            Id = id,
            Name = name,
            Description = description,
            AssetRoot = assetRoot,
            AssetStoragePrefix = assetStoragePrefix,
            TilesetFileName = tilesetFileName,
            DatasetType = datasetType,
            ServingFormat = servingFormat,
            ContentKind = contentKind,
            Extent = extent,
            Crs = crs,
            SourceLayerId = sourceLayerId,
            CachePolicy = new SceneCachePolicy(cacheMaxAge, cacheNoStore),
            EditionGate = editionGate,
            RequiresAuth = requiresAuth,
            IsPublic = isPublic,
            AllowedRoles = allowedRoles,
            Status = status,
            ValidationMessage = validationMessage,
            Revision = revision,
            CreatedAt = createdAt,
            CreatedBy = createdBy,
            UpdatedAt = updatedAt
        };
    }

    private static void AddRecordParameters(DbCommand command, SceneDatasetRecord record, bool includeInsertOnly = true)
    {
        command.Parameters.Add(new NpgsqlParameter("@dataset_id", record.DatasetId));
        if (includeInsertOnly)
        {
            command.Parameters.Add(new NpgsqlParameter("@id", record.Id));
        }
        command.Parameters.Add(new NpgsqlParameter("@name", record.Name));
        command.Parameters.Add(new NpgsqlParameter("@description", (object?)record.Description ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@asset_root", record.AssetRoot));
        command.Parameters.Add(new NpgsqlParameter("@asset_storage_prefix",
            (object?)record.AssetStoragePrefix ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@tileset_file_name",
            string.IsNullOrWhiteSpace(record.TilesetFileName) ? "tileset.json" : record.TilesetFileName));
        command.Parameters.Add(new NpgsqlParameter("@dataset_type", ToDatabaseValue(record.DatasetType)));
        command.Parameters.Add(new NpgsqlParameter("@serving_format",
            record.ServingFormat is { } format ? ToValidatedServingFormatWireValue(format) : DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@content_kind",
            record.ContentKind is { } kind ? ToValidatedContentKindWireValue(kind) : DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@extent_xmin", (object?)record.Extent?.XMin ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@extent_ymin", (object?)record.Extent?.YMin ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@extent_xmax", (object?)record.Extent?.XMax ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@extent_ymax", (object?)record.Extent?.YMax ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@extent_zmin",
            record.Extent?.ZMin is { } zMin ? zMin : DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@extent_zmax",
            record.Extent?.ZMax is { } zMax ? zMax : DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@crs", (object?)record.Crs ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@source_layer_id", (object?)record.SourceLayerId ?? DBNull.Value));

        var cachePolicy = record.CachePolicy ?? SceneCachePolicy.Default;
        command.Parameters.Add(new NpgsqlParameter("@cache_max_age_seconds", cachePolicy.MaxAgeSeconds));
        command.Parameters.Add(new NpgsqlParameter("@cache_no_store", cachePolicy.NoStore));

        command.Parameters.Add(new NpgsqlParameter("@edition_gate", (object?)record.EditionGate ?? DBNull.Value));
        command.Parameters.Add(new NpgsqlParameter("@requires_auth", record.RequiresAuth));
        command.Parameters.Add(new NpgsqlParameter("@is_public", record.IsPublic));

        var rolesArray = record.AllowedRoles?.ToArray();
        var rolesParam = new NpgsqlParameter("@allowed_roles", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = (object?)rolesArray ?? DBNull.Value
        };
        command.Parameters.Add(rolesParam);

        command.Parameters.Add(new NpgsqlParameter("@status", ToDatabaseValue(record.Status)));
        command.Parameters.Add(new NpgsqlParameter("@validation_message",
            (object?)record.ValidationMessage ?? DBNull.Value));

        if (includeInsertOnly)
        {
            command.Parameters.Add(new NpgsqlParameter("@revision", record.Revision <= 0 ? 1 : record.Revision));
            command.Parameters.Add(new NpgsqlParameter("@created_at",
                record.CreatedAt == default ? DateTimeOffset.UtcNow : record.CreatedAt));
            command.Parameters.Add(new NpgsqlParameter("@created_by", record.CreatedBy));
            command.Parameters.Add(new NpgsqlParameter("@updated_at",
                (object?)record.UpdatedAt ?? DBNull.Value));
        }
    }

    private static string ToValidatedServingFormatWireValue(SceneServingFormat format)
        => Enum.IsDefined(format)
            ? SceneServingProjection.ToWireValue(format)
            : throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown scene serving format.");

    private static string ToValidatedContentKindWireValue(SceneContentKind kind)
        => Enum.IsDefined(kind)
            ? SceneServingProjection.ToWireValue(kind)
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown scene content kind.");

    private static string ToDatabaseValue(SceneDatasetType type) => type switch
    {
        SceneDatasetType.HostedTiles => DatasetTypeHostedTiles,
        SceneDatasetType.Terrain => DatasetTypeTerrain,
        SceneDatasetType.Building => DatasetTypeBuilding,
        SceneDatasetType.PointCloud => DatasetTypePointCloud,
        _ => DatasetTypeHostedTiles
    };

    private static SceneDatasetType ParseDatasetType(string value) => value.ToLowerInvariant() switch
    {
        DatasetTypeHostedTiles => SceneDatasetType.HostedTiles,
        DatasetTypeTerrain => SceneDatasetType.Terrain,
        DatasetTypeBuilding => SceneDatasetType.Building,
        DatasetTypePointCloud => SceneDatasetType.PointCloud,
        _ => throw new InvalidOperationException(
            string.Format(CultureInfo.InvariantCulture,
                "Unknown scene dataset type '{0}' in registry.", value))
    };

    private static string ToDatabaseValue(SceneDatasetStatus status) => status switch
    {
        SceneDatasetStatus.Active => StatusActive,
        SceneDatasetStatus.Inactive => StatusInactive,
        SceneDatasetStatus.ValidationFailed => StatusValidationFailed,
        _ => StatusActive
    };

    private static SceneDatasetStatus ParseStatus(string value) => value.ToLowerInvariant() switch
    {
        StatusActive => SceneDatasetStatus.Active,
        StatusInactive => SceneDatasetStatus.Inactive,
        StatusValidationFailed => SceneDatasetStatus.ValidationFailed,
        _ => throw new InvalidOperationException(
            string.Format(CultureInfo.InvariantCulture,
                "Unknown scene dataset status '{0}' in registry.", value))
    };
}
