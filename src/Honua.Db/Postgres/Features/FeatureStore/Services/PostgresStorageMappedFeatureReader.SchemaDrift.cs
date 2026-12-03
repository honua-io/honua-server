// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// A source table can change after it was published. When a read fails the way such a change makes it fail,
// the published columns are compared with the table as it is now, and a drift becomes an error that names the
// layer and the columns instead of an unexplained server error.
internal sealed partial class PostgresStorageMappedFeatureReader
{
    private static readonly HashSet<string> _schemaDriftSqlStates =
    [
        PostgresErrorCodes.UndefinedColumn,
        PostgresErrorCodes.UndefinedTable,
        PostgresErrorCodes.UndefinedFunction,
        PostgresErrorCodes.DatatypeMismatch,
    ];

    private static bool IsPossibleSchemaDrift(PostgresException exception)
        => _schemaDriftSqlStates.Contains(exception.SqlState);

    private async Task ThrowIfSchemaDriftAsync(PostgresException exception)
    {
        if (IsPossibleSchemaDrift(exception) && await DescribeSchemaDriftAsync(exception).ConfigureAwait(false) is { } drift)
        {
            throw drift;
        }
    }

    private const string SourceShapeSql = """
        SELECT to_regclass(@relation) IS NOT NULL,
               EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                       WHERE attrelid = to_regclass(@relation) AND attname = @geometry
                         AND attnum > 0 AND NOT attisdropped)
        """;

    private async Task<SourceSchemaDriftException?> DescribeSchemaDriftAsync(PostgresException exception)
    {
        try
        {
            await using var lease = await OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            var (sourceExists, geometryExists) = await ReadSourceShapeAsync(lease.Connection).ConfigureAwait(false);
            string[] drifted = sourceExists ? await DriftedColumnsAsync(lease.Connection, geometryExists).ConfigureAwait(false) : [];
            if (sourceExists && drifted.Length == 0)
            {
                return null;
            }

            var layerName = _resource.Metadata.Title ?? _resource.Metadata.Name;
            LogSourceSchemaDrift(_logger, layerName, sourceExists ? string.Join(", ", drifted) : "the whole table");
            var hidden = await _readSecurity.ResolveMaskedFieldsAsync(_resource, CancellationToken.None).ConfigureAwait(false);
            var visible = drifted.Except(hidden, StringComparer.OrdinalIgnoreCase).ToArray();
            return SourceSchemaDriftException.ForColumns(
                new SourceSchemaDrift(layerName, visible) { SourceMissing = !sourceExists }, exception);
        }
        catch (Exception check) when (check is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<(bool SourceExists, bool GeometryExists)> ReadSourceShapeAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(SourceShapeSql, connection);
        command.Parameters.AddWithValue("relation", _qualifiedTableName);
        command.Parameters.AddWithValue("geometry", _mapping.GeometryColumn ?? string.Empty);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        return (reader.GetBoolean(0), string.IsNullOrWhiteSpace(_mapping.GeometryColumn) || reader.GetBoolean(1));
    }

    private async Task<string[]> DriftedColumnsAsync(NpgsqlConnection connection, bool geometryExists)
    {
        await using var command = SourceRelationColumns.CreateCommand(
            connection, new SourceRelationName(_mapping.SchemaName ?? "public", _mapping.TableName), transaction: null);
        var current = (await SourceRelationColumns.ReadAsync(command, CancellationToken.None).ConfigureAwait(false))
            .ToDictionary(column => column.Name, column => column.DataType, StringComparer.Ordinal);
        var attributes = _resource.SchemaFields
            .Where(field => field.Type != MetadataV2FieldType.Geometry)
            .Where(field => !current.TryGetValue(field.Name, out var dataType)
                || TypeFamily(PublishFieldTypePolicy.MapPostgresType(dataType)) != TypeFamily(field.Type))
            .Select(field => field.Name);
        return geometryExists ? attributes.ToArray() : [.. attributes, _mapping.GeometryColumn!];
    }

    [LoggerMessage(
        EventId = 7144,
        Level = LogLevel.Error,
        Message = "Layer '{LayerName}' cannot be read: its source table no longer matches the publication "
            + "(changed or missing: {Columns}). Restore the source or republish the layer.")]
    private static partial void LogSourceSchemaDrift(ILogger logger, string layerName, string columns);

    private static MetadataV2FieldType TypeFamily(MetadataV2FieldType type) => type switch
    {
        MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger or MetadataV2FieldType.Float
            or MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => MetadataV2FieldType.Double,
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => MetadataV2FieldType.DateTime,
        _ => type,
    };
}
