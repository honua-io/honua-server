// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed class PostgresZarrStore : IZarrStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<PostgresZarrStore> _logger;
    private readonly string _tableName;

    public PostgresZarrStore(
        NpgsqlDataSource dataSource,
        ILogger<PostgresZarrStore> logger,
        string? schemaName = null)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tableName = SchemaSearchPath.QualifyTable("zarr_store_catalog", schemaName);
    }

    public async Task<ZarrRegistration?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT id, layer_id, name, description, provider, bucket, root_path,
                   root_version, metadata, scan_provenance, metadata_scanned_at, created_at
            FROM {_tableName}
            WHERE id = @id
            """, connection);
        command.Parameters.AddWithValue("id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadRegistration(reader)
            : null;
    }

    public async Task<ZarrRegistration> RegisterAsync(
        ZarrRegistrationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateRegisterCommand(connection, request);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Zarr store INSERT did not return the expected row.");
            }

            return BuildRegisteredRow(request, reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException(
                $"A Zarr store is already registered for layer {request.LayerId} at " +
                $"{request.Provider}://{request.Bucket}/{request.RootPath}.", ex);
        }
    }

    private NpgsqlCommand CreateRegisterCommand(NpgsqlConnection connection, ZarrRegistrationRequest request)
    {
        var command = new NpgsqlCommand($"""
            INSERT INTO {_tableName} (layer_id, name, description, provider, bucket, root_path)
            VALUES (@layerId, @name, @description, @provider, @bucket, @rootPath)
            RETURNING id, created_at
            """, connection);
        command.Parameters.AddWithValue("layerId", request.LayerId);
        command.Parameters.AddWithValue("name", request.Name);
        command.Parameters.AddWithValue("description", (object?)request.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("provider", request.Provider.ToString());
        command.Parameters.AddWithValue("bucket", request.Bucket);
        command.Parameters.AddWithValue("rootPath", request.RootPath);
        return command;
    }

    private static ZarrRegistration BuildRegisteredRow(
        ZarrRegistrationRequest request,
        long id,
        DateTimeOffset createdAt) => new()
        {
            Id = id,
            LayerId = request.LayerId,
            Name = request.Name,
            Description = request.Description,
            Provider = request.Provider,
            Bucket = request.Bucket,
            RootPath = request.RootPath,
            CreatedAt = createdAt
        };

    public async Task<bool> UnregisterAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"DELETE FROM {_tableName} WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);

        var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rows > 0;
    }

    public async Task<ZarrRegistration[]> ListByLayerAsync(int layerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            SELECT id, layer_id, name, description, provider, bucket, root_path,
                   root_version, metadata, scan_provenance, metadata_scanned_at, created_at
            FROM {_tableName}
            WHERE layer_id = @layerId
            ORDER BY created_at DESC, id DESC
            """, connection);
        command.Parameters.AddWithValue("layerId", layerId);

        var results = new List<ZarrRegistration>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadRegistration(reader));
        }

        return results.ToArray();
    }

    public async Task UpdateMetadataAsync(
        long id,
        ZarrStoreMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_tableName}
            SET metadata = @metadata,
                scan_provenance = NULL,
                metadata_scanned_at = NOW()
            WHERE id = @id
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("metadata", NpgsqlDbType.Jsonb, ZarrStoreCatalogJsonContext.Serialize(metadata));

        var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (rows == 0)
        {
            throw new InvalidOperationException($"Zarr registration {id} does not exist.");
        }
    }

    public async Task<bool> UpdateMetadataAsync(
        ZarrMetadataUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update.Metadata);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_tableName}
            SET metadata = @metadata,
                scan_provenance = NULL,
                metadata_scanned_at = NOW()
            WHERE id = @id
              AND root_version IS NOT DISTINCT FROM @rootVersion
            """, connection);
        command.Parameters.AddWithValue("id", update.RegistrationId);
        command.Parameters.AddWithValue("metadata", NpgsqlDbType.Jsonb, ZarrStoreCatalogJsonContext.Serialize(update.Metadata));
        command.Parameters.AddWithValue("rootVersion", (object?)update.ExpectedRootVersion ?? DBNull.Value);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    public async Task<bool> InvalidateMetadataIfRootVersionChangedAsync(
        long id,
        string? rootVersion,
        CancellationToken cancellationToken = default)
    {
        // scan_provenance retains the pre-invalidation metadata copy so a retry after a failed
        // rescan can still preserve derived axes and georeferencing; UpdateMetadataAsync clears it.
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            UPDATE {_tableName}
            SET root_version = @rootVersion,
                scan_provenance = COALESCE(metadata, scan_provenance),
                metadata = NULL,
                metadata_scanned_at = NULL
            WHERE id = @id
              AND root_version IS DISTINCT FROM @rootVersion
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("rootVersion", (object?)rootVersion ?? DBNull.Value);

        var invalidated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        if (invalidated)
        {
            PostgresRasterLog.ZarrMetadataInvalidated(_logger, id);
        }

        return invalidated;
    }

    private static ZarrRegistration ReadRegistration(DbDataReader reader)
    {
        var providerText = reader.GetString(reader.GetOrdinal("provider"));
        if (!Enum.TryParse<CloudStorageProvider>(providerText, out var provider))
        {
            throw new InvalidDataException($"Unknown cloud storage provider '{providerText}'.");
        }

        var metadataOrd = reader.GetOrdinal("metadata");
        var metadata = reader.IsDBNull(metadataOrd)
            ? null
            : ZarrStoreCatalogJsonContext.Deserialize(reader.GetString(metadataOrd));
        var provenanceOrd = reader.GetOrdinal("scan_provenance");
        var retainedMetadata = reader.IsDBNull(provenanceOrd)
            ? null
            : ZarrStoreCatalogJsonContext.Deserialize(reader.GetString(provenanceOrd));
        var scannedOrd = reader.GetOrdinal("metadata_scanned_at");
        var rootVersionOrd = reader.GetOrdinal("root_version");

        return new ZarrRegistration
        {
            Id = reader.GetInt64(reader.GetOrdinal("id")),
            LayerId = reader.GetInt32(reader.GetOrdinal("layer_id")),
            Name = reader.GetString(reader.GetOrdinal("name")),
            Description = reader.IsDBNull(reader.GetOrdinal("description"))
                ? null
                : reader.GetString(reader.GetOrdinal("description")),
            Provider = provider,
            Bucket = reader.GetString(reader.GetOrdinal("bucket")),
            RootPath = reader.GetString(reader.GetOrdinal("root_path")),
            RootVersion = reader.IsDBNull(rootVersionOrd) ? null : reader.GetString(rootVersionOrd),
            Metadata = metadata,
            RetainedMetadata = retainedMetadata,
            MetadataScannedAt = reader.IsDBNull(scannedOrd)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(scannedOrd),
            CreatedAt = reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("created_at"))
        };
    }
}
