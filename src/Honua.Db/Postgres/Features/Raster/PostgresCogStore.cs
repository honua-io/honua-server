// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed class PostgresCogStore : ICogStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresCogStore> _logger;
    private readonly string _tableName;

    public PostgresCogStore(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresCogStore> logger,
        string? schemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tableName = SchemaSearchPath.QualifyTable("cloud_raster_catalog", schemaName);
    }

    public async Task<CogRegistration?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, layer_id, name, description, provider, bucket, object_key,
                   width, height, band_count, pixel_type, srid, compression,
                   tile_width, tile_height, overview_levels,
                   extent_xmin, extent_ymin, extent_xmax, extent_ymax,
                   bits_per_sample, predictor, is_little_endian, photometric_interpretation,
                   planar_configuration, nodata,
                   ifd_cache, object_etag, object_size_bytes, metadata_scanned_at, created_at
            FROM {_tableName}
            WHERE id = @id
            """;
        command.AddParameter("@id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadRegistration(reader);
    }

    public async Task<CogRegistration> RegisterAsync(CogRegistrationRequest request, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {_tableName} (layer_id, name, description, provider, bucket, object_key)
            VALUES (@layerId, @name, @description, @provider, @bucket, @objectKey)
            RETURNING id, created_at
            """;
        command.AddParameter("@layerId", request.LayerId);
        command.AddParameter("@name", request.Name);
        command.AddParameter("@description", (object?)request.Description ?? DBNull.Value);
        command.AddParameter("@provider", request.Provider.ToString());
        command.AddParameter("@bucket", request.Bucket);
        command.AddParameter("@objectKey", request.ObjectKey);

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("COG registration INSERT did not return the expected row.");
            }

            return new CogRegistration
            {
                Id = reader.GetInt64(0),
                LayerId = request.LayerId,
                Name = request.Name,
                Description = request.Description,
                Provider = request.Provider,
                Bucket = request.Bucket,
                ObjectKey = request.ObjectKey,
                CreatedAt = reader.GetDateTime(1)
            };
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException(
                $"A COG is already registered for {request.Provider}://{request.Bucket}/{request.ObjectKey}. " +
                $"Layer {request.LayerId} already has that object registered.", ex);
        }
    }

    public async Task<bool> UnregisterAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {_tableName} WHERE id = @id";
        command.AddParameter("@id", id);

        var rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rows > 0;
    }

    public async Task<CogRegistration[]> ListByLayerAsync(int layerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT id, layer_id, name, description, provider, bucket, object_key,
                   width, height, band_count, pixel_type, srid, compression,
                   tile_width, tile_height, overview_levels,
                   extent_xmin, extent_ymin, extent_xmax, extent_ymax,
                   bits_per_sample, predictor, is_little_endian, photometric_interpretation,
                   planar_configuration, nodata,
                   ifd_cache, object_etag, object_size_bytes, metadata_scanned_at, created_at
            FROM {_tableName}
            WHERE layer_id = @layerId
            ORDER BY created_at DESC
            """;
        command.AddParameter("@layerId", layerId);

        var results = new List<CogRegistration>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadRegistration(reader));
        }

        return results.ToArray();
    }

    public async Task UpdateMetadataAsync(long id, CogMetadata metadata, byte[]? ifdCache, CancellationToken cancellationToken = default)
    {
        await using var connection = await _connectionProvider.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        command.CommandText = $"""
            UPDATE {_tableName}
            SET width = @width, height = @height, band_count = @bandCount,
                pixel_type = @pixelType, srid = @srid, compression = @compression,
                tile_width = @tileWidth, tile_height = @tileHeight,
                overview_levels = @overviewLevels::jsonb,
                extent_xmin = @xmin, extent_ymin = @ymin,
                extent_xmax = @xmax, extent_ymax = @ymax,
                bits_per_sample = @bitsPerSample, predictor = @predictor, is_little_endian = @isLittleEndian,
                photometric_interpretation = @photometricInterpretation, planar_configuration = @planarConfiguration, nodata = @noData,
                ifd_cache = @ifdCache,
                object_etag = @objectEtag,
                object_size_bytes = @objectSizeBytes,
                metadata_scanned_at = NOW()
            WHERE id = @id
            """;
        command.AddParameter("@id", id);
        AddMetadataParameters(command, metadata);
        command.AddParameter("@ifdCache", (object?)ifdCache ?? DBNull.Value);
        var hasPersistedCache = CogIfdCacheSerializer.TryDeserialize(ifdCache, out var persisted);
        command.AddParameter("@objectEtag", hasPersistedCache ? persisted!.ETag : DBNull.Value);
        command.AddParameter("@objectSizeBytes", hasPersistedCache ? persisted!.ObjectSizeBytes : DBNull.Value);

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddMetadataParameters(System.Data.Common.DbCommand command, CogMetadata metadata)
    {
        command.AddParameter("@width", metadata.Width);
        command.AddParameter("@height", metadata.Height);
        command.AddParameter("@bandCount", metadata.BandCount);
        command.AddParameter("@pixelType", metadata.PixelType);
        command.AddParameter("@srid", metadata.Srid);
        command.AddParameter("@compression", metadata.Compression);
        command.AddParameter("@tileWidth", metadata.TileWidth);
        command.AddParameter("@tileHeight", metadata.TileHeight);
        var overviewSummaries = metadata.OverviewLevels
            .Select(o => new CogOverviewLevelSummary(o.Level, o.Width, o.Height))
            .ToArray();
        command.AddParameter("@overviewLevels", JsonSerializer.Serialize(overviewSummaries, RasterJsonContext.Default.CogOverviewLevelSummaryArray));
        command.AddParameter("@xmin", metadata.Extent.XMin);
        command.AddParameter("@ymin", metadata.Extent.YMin);
        command.AddParameter("@xmax", metadata.Extent.XMax);
        command.AddParameter("@ymax", metadata.Extent.YMax);
        command.AddParameter("@bitsPerSample", metadata.BitsPerSample);
        command.AddParameter("@predictor", metadata.Predictor);
        command.AddParameter("@isLittleEndian", metadata.IsLittleEndian);
        command.AddParameter("@photometricInterpretation", metadata.PhotometricInterpretation);
        command.AddParameter("@planarConfiguration", metadata.PlanarConfiguration);
        command.AddParameter("@noData", (object?)metadata.NoData ?? DBNull.Value);
    }

    private static CogRegistration ReadRegistration(System.Data.Common.DbDataReader reader)
    {
        var providerStr = reader.GetString(reader.GetOrdinal("provider"));
        if (!Enum.TryParse<CloudStorageProvider>(providerStr, out var provider))
        {
            throw new InvalidDataException(
                $"Unknown cloud storage provider '{providerStr}' in cloud_raster_catalog row. " +
                "Valid providers: AwsS3, AzureBlob.");
        }

        var widthOrd = reader.GetOrdinal("width");
        var heightOrd = reader.GetOrdinal("height");
        var bandCountOrd = reader.GetOrdinal("band_count");
        var pixelTypeOrd = reader.GetOrdinal("pixel_type");
        var sridOrd = reader.GetOrdinal("srid");
        var compressionOrd = reader.GetOrdinal("compression");
        var tileWidthOrd = reader.GetOrdinal("tile_width");
        var tileHeightOrd = reader.GetOrdinal("tile_height");
        var overviewLevelsOrd = reader.GetOrdinal("overview_levels");
        var ifdCacheOrd = reader.GetOrdinal("ifd_cache");
        var objectEtagOrd = reader.GetOrdinal("object_etag");
        var objectSizeOrd = reader.GetOrdinal("object_size_bytes");
        var metadataScannedOrd = reader.GetOrdinal("metadata_scanned_at");
        var xminOrd = reader.GetOrdinal("extent_xmin");
        var yminOrd = reader.GetOrdinal("extent_ymin");
        var xmaxOrd = reader.GetOrdinal("extent_xmax");
        var ymaxOrd = reader.GetOrdinal("extent_ymax");

        var ifdCache = reader.IsDBNull(ifdCacheOrd) ? null : (byte[])reader[ifdCacheOrd];
        var hasPersistedCache = CogIfdCacheSerializer.TryDeserialize(ifdCache, out var persistedCache);

        CogMetadata? metadata = null;
        if (!reader.IsDBNull(widthOrd))
        {
            var overviewLevels = RestoreOverviewLevels(reader, overviewLevelsOrd, hasPersistedCache ? persistedCache : null);

            metadata = ReadDecodeFields(reader, new CogMetadata(
                reader.GetInt32(widthOrd),
                reader.GetInt32(heightOrd),
                reader.IsDBNull(bandCountOrd) ? 1 : reader.GetInt32(bandCountOrd),
                reader.IsDBNull(pixelTypeOrd) ? "uint8" : reader.GetString(pixelTypeOrd),
                reader.IsDBNull(sridOrd) ? 0 : reader.GetInt32(sridOrd),
                reader.IsDBNull(compressionOrd) ? "" : reader.GetString(compressionOrd),
                reader.IsDBNull(tileWidthOrd) ? 256 : reader.GetInt32(tileWidthOrd),
                reader.IsDBNull(tileHeightOrd) ? 256 : reader.GetInt32(tileHeightOrd),
                overviewLevels,
                new RasterExtent
                {
                    XMin = reader.IsDBNull(xminOrd) ? 0 : reader.GetDouble(xminOrd),
                    YMin = reader.IsDBNull(yminOrd) ? 0 : reader.GetDouble(yminOrd),
                    XMax = reader.IsDBNull(xmaxOrd) ? 0 : reader.GetDouble(xmaxOrd),
                    YMax = reader.IsDBNull(ymaxOrd) ? 0 : reader.GetDouble(ymaxOrd),
                    Srid = reader.IsDBNull(sridOrd) ? 0 : reader.GetInt32(sridOrd)
                }));
        }

        var objectEtag = reader.IsDBNull(objectEtagOrd) ? persistedCache?.ETag : reader.GetString(objectEtagOrd);
        long? objectSizeBytes = reader.IsDBNull(objectSizeOrd) ? persistedCache?.ObjectSizeBytes : reader.GetInt64(objectSizeOrd);

        return new CogRegistration
        {
            Id = reader.GetInt64(reader.GetOrdinal("id")),
            LayerId = reader.GetInt32(reader.GetOrdinal("layer_id")),
            Name = reader.GetString(reader.GetOrdinal("name")),
            Description = reader.IsDBNull(reader.GetOrdinal("description")) ? null : reader.GetString(reader.GetOrdinal("description")),
            Provider = provider,
            Bucket = reader.GetString(reader.GetOrdinal("bucket")),
            ObjectKey = reader.GetString(reader.GetOrdinal("object_key")),
            Metadata = metadata,
            IfdCache = ifdCache,
            ObjectETag = objectEtag,
            ObjectSizeBytes = objectSizeBytes,
            MetadataScannedAt = reader.IsDBNull(metadataScannedOrd) ? null : reader.GetDateTime(metadataScannedOrd),
            CreatedAt = reader.GetDateTime(reader.GetOrdinal("created_at"))
        };
    }

    private static CogOverviewLevel[] RestoreOverviewLevels(
        System.Data.Common.DbDataReader reader,
        int overviewLevelsOrd,
        CogPersistedIfdCache? persistedCache)
    {
        if (persistedCache is not null)
        {
            return CogIfdCacheSerializer.ToOverviewLevels(persistedCache);
        }

        if (reader.IsDBNull(overviewLevelsOrd))
        {
            return [];
        }

        var json = reader.GetString(overviewLevelsOrd);
        var summaries = JsonSerializer.Deserialize(json, RasterJsonContext.Default.CogOverviewLevelSummaryArray);
        return summaries is { Length: > 0 }
            ? summaries.Select(s => new CogOverviewLevel(s.Level, s.Width, s.Height, 0, [], [])).ToArray()
            : [];
    }

    // How the scan decoded the samples and its NoData value. Rows scanned before these columns
    // existed hold NULLs, which keep the record defaults until the COG is scanned again.
    private static CogMetadata ReadDecodeFields(System.Data.Common.DbDataReader reader, CogMetadata metadata)
    {
        var bitsOrd = reader.GetOrdinal("bits_per_sample");
        var predictorOrd = reader.GetOrdinal("predictor");
        var littleEndianOrd = reader.GetOrdinal("is_little_endian");
        var photometricOrd = reader.GetOrdinal("photometric_interpretation");
        var planarOrd = reader.GetOrdinal("planar_configuration");
        var noDataOrd = reader.GetOrdinal("nodata");
        return metadata with
        {
            BitsPerSample = reader.IsDBNull(bitsOrd) ? metadata.BitsPerSample : reader.GetInt32(bitsOrd),
            Predictor = reader.IsDBNull(predictorOrd) ? metadata.Predictor : reader.GetInt32(predictorOrd),
            IsLittleEndian = reader.IsDBNull(littleEndianOrd) ? metadata.IsLittleEndian : reader.GetBoolean(littleEndianOrd),
            PhotometricInterpretation = reader.IsDBNull(photometricOrd) ? metadata.PhotometricInterpretation : reader.GetInt32(photometricOrd),
            PlanarConfiguration = reader.IsDBNull(planarOrd) ? metadata.PlanarConfiguration : reader.GetInt32(planarOrd),
            NoData = reader.IsDBNull(noDataOrd) ? metadata.NoData : reader.GetString(noDataOrd),
        };
    }
}
