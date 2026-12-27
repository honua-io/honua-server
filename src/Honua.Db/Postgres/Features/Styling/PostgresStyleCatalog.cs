// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Styling;

internal sealed class PostgresStyleCatalog : IStyleCatalog
{
    private const string SelectColumns = """
        style_id,
        title,
        description,
        maplibre_style,
        drawing_info,
        style_version,
        created_at,
        updated_at,
        revised_by,
        change_summary
        """;

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _stylesTable;
    private readonly string _refsTable;
    private readonly string _layersTable;

    public PostgresStyleCatalog(
        IAdoNetDatabaseConnectionProvider connectionProvider,
        string? schemaName = null,
        string? residentSchemaName = null)
    {
        _connectionProvider = connectionProvider ?? throw new ArgumentNullException(nameof(connectionProvider));
        var residentSchema = residentSchemaName ?? schemaName;
        _stylesTable = Infrastructure.SchemaSearchPath.QualifyTable("styles", residentSchema);
        _refsTable = Infrastructure.SchemaSearchPath.QualifyTable("layer_style_refs", residentSchema);
        _layersTable = Infrastructure.SchemaSearchPath.QualifyTable("layers", schemaName);
    }

    public async Task<StyleCatalogRecord?> GetStyleAsync(string styleId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        var sql = $"""
            SELECT {SelectColumns}
            FROM {_stylesTable}
            WHERE style_id = @styleId
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("@styleId", styleId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadStyle(reader);
    }

    public async Task<IReadOnlyList<StyleCatalogRecord>> ListStylesAsync(CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {SelectColumns}
            FROM {_stylesTable}
            ORDER BY style_id
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        var results = new List<StyleCatalogRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadStyle(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<StyleCatalogRecord>> GetStylesForLayerAsync(int layerId, CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT {QualifiedSelectColumns("s")}
            FROM {_refsTable} r
            JOIN {_stylesTable} s ON s.style_id = r.style_id
            WHERE r.layer_id = @layerId
            ORDER BY r.ordinal, s.style_id
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("@layerId", layerId);

        var results = new List<StyleCatalogRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadStyle(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<StyleLayerAssociation>> ListAssociationsAsync(CancellationToken cancellationToken = default)
    {
        var sql = $"""
            SELECT layer_id, style_id, ordinal
            FROM {_refsTable}
            ORDER BY layer_id, ordinal, style_id
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);

        var results = new List<StyleLayerAssociation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new StyleLayerAssociation(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2)));
        }

        return results;
    }

    public async Task<StyleCatalogRecord?> CreateStyleAsync(
        string styleId,
        string mapLibreStyleJson,
        string? title = null,
        string? description = null,
        string? drawingInfoJson = null,
        string? revisedBy = null,
        string? changeSummary = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapLibreStyleJson);

        var sql = $"""
            INSERT INTO {_stylesTable}
                (style_id, title, description, maplibre_style, drawing_info,
                 style_version, created_at, updated_at, revised_by, change_summary)
            VALUES
                (@styleId, @title, @description, @mapLibreStyle, @drawingInfo,
                 1, NOW(), NOW(), @revisedBy, @changeSummary)
            ON CONFLICT (style_id) DO NOTHING
            RETURNING {SelectColumns}
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        AddNullableText(command, "@title", title);
        AddNullableText(command, "@description", description);
        AddJsonb(command, "@mapLibreStyle", mapLibreStyleJson);
        AddNullableJsonb(command, "@drawingInfo", drawingInfoJson);
        AddNullableText(command, "@revisedBy", revisedBy);
        AddNullableText(command, "@changeSummary", changeSummary);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return ReadStyle(reader);
    }

    public async Task<StyleCatalogRecord> UpsertStyleAsync(
        string styleId,
        string mapLibreStyleJson,
        string? title = null,
        string? description = null,
        string? drawingInfoJson = null,
        string? revisedBy = null,
        string? changeSummary = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapLibreStyleJson);

        var sql = $"""
            INSERT INTO {_stylesTable}
                (style_id, title, description, maplibre_style, drawing_info,
                 style_version, created_at, updated_at, revised_by, change_summary)
            VALUES
                (@styleId, @title, @description, @mapLibreStyle, @drawingInfo,
                 1, NOW(), NOW(), @revisedBy, @changeSummary)
            ON CONFLICT (style_id) DO UPDATE SET
                title = COALESCE(EXCLUDED.title, {_stylesTable}.title),
                description = COALESCE(EXCLUDED.description, {_stylesTable}.description),
                maplibre_style = EXCLUDED.maplibre_style,
                drawing_info = EXCLUDED.drawing_info,
                style_version = {_stylesTable}.style_version + 1,
                updated_at = NOW(),
                revised_by = EXCLUDED.revised_by,
                change_summary = EXCLUDED.change_summary
            RETURNING {SelectColumns}
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        AddNullableText(command, "@title", title);
        AddNullableText(command, "@description", description);
        AddJsonb(command, "@mapLibreStyle", mapLibreStyleJson);
        AddNullableJsonb(command, "@drawingInfo", drawingInfoJson);
        AddNullableText(command, "@revisedBy", revisedBy);
        AddNullableText(command, "@changeSummary", changeSummary);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return ReadStyle(reader);
    }

    public async Task<StyleCatalogRecord?> UpdateStyleAsync(
        string styleId,
        string mapLibreStyleJson,
        string? title = null,
        string? description = null,
        string? drawingInfoJson = null,
        string? revisedBy = null,
        string? changeSummary = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapLibreStyleJson);

        var sql = $"""
            UPDATE {_stylesTable}
            SET title = COALESCE(@title, title),
                description = COALESCE(@description, description),
                maplibre_style = @mapLibreStyle,
                drawing_info = @drawingInfo,
                style_version = style_version + 1,
                updated_at = NOW(),
                revised_by = @revisedBy,
                change_summary = @changeSummary
            WHERE style_id = @styleId
            RETURNING {SelectColumns}
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        AddNullableText(command, "@title", title);
        AddNullableText(command, "@description", description);
        AddJsonb(command, "@mapLibreStyle", mapLibreStyleJson);
        AddNullableJsonb(command, "@drawingInfo", drawingInfoJson);
        AddNullableText(command, "@revisedBy", revisedBy);
        AddNullableText(command, "@changeSummary", changeSummary);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadStyle(reader)
            : null;
    }

    public async Task<StyleCatalogRecord?> UpdateStyleIfVersionAsync(
        string styleId,
        ConditionalStyleWrite write,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentException.ThrowIfNullOrWhiteSpace(write.MapLibreStyleJson);

        var sql = $"""
            UPDATE {_stylesTable}
            SET maplibre_style = @mapLibreStyle,
                drawing_info = @drawingInfo,
                style_version = style_version + 1,
                updated_at = NOW(),
                revised_by = NULL,
                change_summary = NULL
            WHERE style_id = @styleId AND style_version = @expectedVersion
            RETURNING {SelectColumns}
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        _ = command.Parameters.AddWithValue("@expectedVersion", write.ExpectedVersion);
        AddJsonb(command, "@mapLibreStyle", write.MapLibreStyleJson);
        AddNullableJsonb(command, "@drawingInfo", write.DrawingInfoJson);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadStyle(reader)
            : null;
    }

    public async Task<StyleCatalogDeleteResult> DeleteStyleAsync(
        string styleId,
        int? protectedLayerId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Lock the style row before inspecting associations. Association INSERTs take a
        // foreign-key key-share lock on this row, so this serializes concurrent association
        // changes with the guarded delete and closes the snapshot/delete race.
        var lockSql = $"SELECT 1 FROM {_stylesTable} WHERE style_id = @styleId FOR UPDATE";
        await using (var lockCommand = new NpgsqlCommand(lockSql, connection, transaction))
        {
            _ = lockCommand.Parameters.AddWithValue("@styleId", styleId);
            if (await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return new StyleCatalogDeleteResult(StyleCatalogDeleteStatus.NotFound, []);
            }
        }

        var associatedLayerIds = new List<int>();
        var associationsSql = $"SELECT layer_id FROM {_refsTable} WHERE style_id = @styleId ORDER BY layer_id";
        await using (var associationsCommand = new NpgsqlCommand(associationsSql, connection, transaction))
        {
            _ = associationsCommand.Parameters.AddWithValue("@styleId", styleId);
            await using var reader = await associationsCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                associatedLayerIds.Add(reader.GetInt32(0));
            }
        }

        if (protectedLayerId.HasValue)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return new StyleCatalogDeleteResult(StyleCatalogDeleteStatus.Protected, associatedLayerIds);
        }

        // layer_style_refs cascades on delete (FK ON DELETE CASCADE).
        var deleteSql = $"DELETE FROM {_stylesTable} WHERE style_id = @styleId";
        await using (var deleteCommand = new NpgsqlCommand(deleteSql, connection, transaction))
        {
            _ = deleteCommand.Parameters.AddWithValue("@styleId", styleId);
            _ = await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return new StyleCatalogDeleteResult(
            StyleCatalogDeleteStatus.Deleted,
            associatedLayerIds.Distinct().ToArray());
    }

    public async Task<bool> AssociateLayerAsync(int layerId, string styleId, int ordinal = 0, CancellationToken cancellationToken = default)
        => await AssociateAndReadAsync((layerId, styleId, ordinal), cancellationToken).ConfigureAwait(false) is not null;

    public Task<StyleCatalogRecord?> AssociatePrimaryLayerAsync(int layerId, string styleId, CancellationToken cancellationToken = default)
        => AssociateAndReadAsync((layerId, styleId, 0), cancellationToken);

    private async Task<StyleCatalogRecord?> AssociateAndReadAsync(
        (int LayerId, string StyleId, int Ordinal) reference, CancellationToken cancellationToken)
    {
        var (layerId, styleId, ordinal) = reference;
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        var sql = $"""
            INSERT INTO {_refsTable} (layer_id, style_id, ordinal)
            VALUES (@layerId, @styleId, @ordinal)
            ON CONFLICT (layer_id, style_id) DO UPDATE SET ordinal = EXCLUDED.ordinal
            """;

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // Serialize association changes per layer, including an initially empty
        // association set. A primary promotion must never leave two ordinal-zero
        // styles visible to catalog readers or graph reconciliation.
        await using (var lockCommand = new NpgsqlCommand(
            $"SELECT layer_id FROM {_layersTable} WHERE layer_id = @layerId FOR UPDATE", connection, transaction))
        {
            _ = lockCommand.Parameters.AddWithValue("@layerId", layerId);
            if (await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }
        }

        var preset = await ReadLockedStyleAsync((connection, transaction), styleId, cancellationToken).ConfigureAwait(false);
        if (preset is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        _ = command.Parameters.AddWithValue("@layerId", layerId);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        _ = command.Parameters.AddWithValue("@ordinal", ordinal);

        var affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (affected > 0 && ordinal == 0)
        {
            var reorderSql = $"""
                WITH last_alternate AS (
                    SELECT COALESCE(MAX(ordinal), 0) AS ordinal
                    FROM {_refsTable}
                    WHERE layer_id = @layerId
                ), demoted AS (
                    SELECT style_id,
                        (SELECT ordinal FROM last_alternate) + ROW_NUMBER() OVER (ORDER BY style_id)::integer AS new_ordinal
                    FROM {_refsTable}
                    WHERE layer_id = @layerId AND style_id <> @styleId AND ordinal = 0
                )
                UPDATE {_refsTable} AS refs
                SET ordinal = demoted.new_ordinal
                FROM demoted
                WHERE refs.layer_id = @layerId AND refs.style_id = demoted.style_id
                """;
            await using var reorder = new NpgsqlCommand(reorderSql, connection, transaction);
            _ = reorder.Parameters.AddWithValue("@layerId", layerId);
            _ = reorder.Parameters.AddWithValue("@styleId", styleId);
            _ = await reorder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
        return affected > 0 ? preset : null;
    }

    private async Task<StyleCatalogRecord?> ReadLockedStyleAsync(
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction) database, string styleId, CancellationToken cancellationToken)
    {
        // Hold the style revision until the association and its recorded result agree.
        await using var command = new NpgsqlCommand(
            $"SELECT {SelectColumns} FROM {_stylesTable} WHERE style_id = @styleId FOR UPDATE", database.Connection, database.Transaction);
        _ = command.Parameters.AddWithValue("@styleId", styleId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadStyle(reader) : null;
    }

    private static string QualifiedSelectColumns(string alias) =>
        string.Join(
            ",\n",
            SelectColumns
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(column => $"{alias}.{column.TrimEnd(',')}"));

    private static void AddJsonb(NpgsqlCommand command, string name, string value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Jsonb) { Value = value });

    private static void AddNullableJsonb(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Jsonb)
        {
            Value = string.IsNullOrWhiteSpace(value) ? DBNull.Value : value
        });

    private static void AddNullableText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(value) ? DBNull.Value : value
        });

    private static StyleCatalogRecord ReadStyle(NpgsqlDataReader reader)
    {
        return new StyleCatalogRecord
        {
            StyleId = reader.GetString(0),
            Title = reader.IsDBNull(1) ? null : reader.GetString(1),
            Description = reader.IsDBNull(2) ? null : reader.GetString(2),
            MapLibreStyleJson = reader.GetString(3),
            DrawingInfoJson = reader.IsDBNull(4) ? null : reader.GetString(4),
            StyleVersion = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
            CreatedAt = ReadUtc(reader, 6),
            UpdatedAt = ReadUtc(reader, 7),
            RevisedBy = reader.IsDBNull(8) ? null : reader.GetString(8),
            ChangeSummary = reader.IsDBNull(9) ? null : reader.GetString(9)
        };
    }

    private static DateTimeOffset ReadUtc(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? default
            : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc));
}
