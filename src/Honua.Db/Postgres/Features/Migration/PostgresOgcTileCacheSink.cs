// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class PostgresOgcTileCacheSink : IOgcTileCacheSink
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresOgcTileCacheSink> _logger;

    public PostgresOgcTileCacheSink(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        ILogger<PostgresOgcTileCacheSink> logger)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<string> EnsureTileCacheAsync(
        OgcTileCacheDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var cacheId = BuildTileCacheId(descriptor);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = lease.Connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO honua.tile_caches (
                tile_cache_id,
                layer_identifier,
                tile_matrix_set,
                source_service_url,
                tile_format,
                style_identifier,
                min_zoom,
                max_zoom,
                data_type,
                tileset_title)
            VALUES (
                @tile_cache_id,
                @layer_identifier,
                @tile_matrix_set,
                @source_service_url,
                @tile_format,
                @style_identifier,
                @min_zoom,
                @max_zoom,
                COALESCE(@data_type, 'raster'),
                @tileset_title)
            ON CONFLICT (tile_cache_id) DO UPDATE
                SET min_zoom      = LEAST(honua.tile_caches.min_zoom, EXCLUDED.min_zoom),
                    max_zoom      = GREATEST(honua.tile_caches.max_zoom, EXCLUDED.max_zoom),
                    data_type     = COALESCE(EXCLUDED.data_type, honua.tile_caches.data_type),
                    tileset_title = COALESCE(EXCLUDED.tileset_title, honua.tile_caches.tileset_title),
                    updated_at    = NOW();
            """;
        cmd.Parameters.AddWithValue("tile_cache_id", cacheId);
        cmd.Parameters.AddWithValue("layer_identifier", descriptor.LayerIdentifier);
        cmd.Parameters.AddWithValue("tile_matrix_set", descriptor.TileMatrixSetIdentifier);
        cmd.Parameters.AddWithValue("source_service_url", descriptor.SourceServiceUrl);
        cmd.Parameters.AddWithValue("tile_format", descriptor.TileFormat);
        cmd.Parameters.AddWithValue("style_identifier", descriptor.StyleIdentifier);
        cmd.Parameters.AddWithValue("min_zoom", descriptor.MinZoom);
        cmd.Parameters.AddWithValue("max_zoom", descriptor.MaxZoom);
        cmd.Parameters.AddWithValue("data_type", (object?)descriptor.DataType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("tileset_title", (object?)descriptor.Title ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        Log.CacheEnsured(_logger, cacheId, descriptor.LayerIdentifier, descriptor.TileMatrixSetIdentifier);

        return cacheId;
    }

    public async Task<OgcTileCacheWriteStatus> WriteTileAsync(
        OgcTileCacheRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = CreateWriteCommand(lease.Connection, record, "DO NOTHING");
        var inserted = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (inserted == 1)
        {
            return OgcTileCacheWriteStatus.Inserted;
        }

        return OgcTileCacheWriteStatus.AlreadyPresent;
    }

    public async Task<int> ReplaceTilesAsync(
        string tileCacheId,
        IAsyncEnumerable<OgcTileCacheRecord> tiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tileCacheId);
        ArgumentNullException.ThrowIfNull(tiles);

        await using var lease = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await lease.Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Two imports of one cache run one after the other, so neither leaves tiles of the other behind.
        await using (var serialize = new NpgsqlCommand(
            "SELECT 1 FROM honua.tile_caches WHERE tile_cache_id = @tile_cache_id FOR UPDATE;", lease.Connection, transaction))
        {
            serialize.Parameters.AddWithValue("tile_cache_id", tileCacheId);
            await serialize.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var clear = new NpgsqlCommand(
            "DELETE FROM honua.tile_cache_entries WHERE tile_cache_id = @tile_cache_id;", lease.Connection, transaction))
        {
            clear.Parameters.AddWithValue("tile_cache_id", tileCacheId);
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var written = 0;
        await foreach (var tile in tiles.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await using var write = CreateWriteCommand(lease.Connection, tile, """
                DO UPDATE SET
                    content_type = EXCLUDED.content_type,
                    content = EXCLUDED.content,
                    source_url = EXCLUDED.source_url
                """);
            write.Transaction = transaction;
            await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            written++;
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return written;
    }

    private static NpgsqlCommand CreateWriteCommand(NpgsqlConnection connection, OgcTileCacheRecord record, string onConflict)
    {
        var command = new NpgsqlCommand($"""
            INSERT INTO honua.tile_cache_entries (
                tile_cache_id,
                zoom_level,
                tile_column,
                tile_row,
                content_type,
                content,
                source_url)
            VALUES (
                @tile_cache_id,
                @zoom_level,
                @tile_column,
                @tile_row,
                @content_type,
                @content,
                @source_url)
            ON CONFLICT (tile_cache_id, zoom_level, tile_column, tile_row) {onConflict};
            """, connection);
        command.Parameters.AddWithValue("tile_cache_id", record.TileCacheId);
        command.Parameters.AddWithValue("zoom_level", record.Z);
        command.Parameters.AddWithValue("tile_column", record.X);
        command.Parameters.AddWithValue("tile_row", record.Y);
        command.Parameters.AddWithValue("content_type", record.ContentType);
        command.Parameters.Add("content", NpgsqlDbType.Bytea).Value = record.Content;
        command.Parameters.AddWithValue("source_url", record.SourceUrl);
        return command;
    }

    internal static string BuildTileCacheId(OgcTileCacheDescriptor descriptor)
    {
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{descriptor.LayerIdentifier}|{descriptor.TileMatrixSetIdentifier}|{descriptor.StyleIdentifier}|{descriptor.TileFormat}|{descriptor.SourceServiceUrl}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var fingerprint = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        return $"tilecache:{SanitizeSlug(descriptor.LayerIdentifier)}:{SanitizeSlug(descriptor.TileMatrixSetIdentifier)}:{fingerprint}";
    }

    private static string SanitizeSlug(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.AsSpan())
        {
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-');
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "_" : slug;
    }

    private static partial class Log
    {
        [LoggerMessage(7960, LogLevel.Information,
            "Tile cache {TileCacheId} ensured for layer {Layer} tile-matrix-set {TileMatrixSet}")]
        public static partial void CacheEnsured(ILogger logger, string tileCacheId, string layer, string tileMatrixSet);
    }
}
