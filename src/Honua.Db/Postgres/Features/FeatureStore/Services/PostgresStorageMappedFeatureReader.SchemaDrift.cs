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

    private async Task<SourceSchemaDriftException?> DescribeSchemaDriftAsync(PostgresException exception)
    {
        try
        {
            await using var lease = await OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            await using var command = SourceRelationColumns.CreateCommand(
                lease.Connection, new SourceRelationName(_mapping.SchemaName ?? "public", _mapping.TableName), transaction: null);
            var current = (await SourceRelationColumns.ReadAsync(command, CancellationToken.None).ConfigureAwait(false))
                .ToDictionary(column => column.Name, column => column.DataType, StringComparer.Ordinal);
            string[] drifted = current.Count == 0 ? [] : DriftedColumns(current);
            if (current.Count > 0 && drifted.Length == 0)
            {
                return null;
            }

            var layerName = _resource.Metadata.Title ?? _resource.Metadata.Name;
            LogSourceSchemaDrift(_logger, layerName, string.Join(", ", drifted));
            return SourceSchemaDriftException.ForColumns(new SourceSchemaDrift(layerName, drifted), exception);
        }
        catch (Exception check) when (check is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    private string[] DriftedColumns(Dictionary<string, string> current)
        => _resource.SchemaFields
            .Where(field => field.Type != MetadataV2FieldType.Geometry)
            .Where(field => !current.TryGetValue(field.Name, out var dataType)
                || TypeFamily(PublishFieldTypePolicy.MapPostgresType(dataType)) != TypeFamily(field.Type))
            .Select(field => field.Name)
            .ToArray();

    [LoggerMessage(
        EventId = 7144,
        Level = LogLevel.Error,
        Message = "Layer '{LayerName}' cannot be read: its source table no longer matches the publication "
            + "(changed or missing columns: '{Columns}'; none listed means the table is gone). Restore the source or republish the layer.")]
    private static partial void LogSourceSchemaDrift(ILogger logger, string layerName, string columns);

    private static MetadataV2FieldType TypeFamily(MetadataV2FieldType type) => type switch
    {
        MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger or MetadataV2FieldType.Float
            or MetadataV2FieldType.Double or MetadataV2FieldType.Decimal => MetadataV2FieldType.Double,
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => MetadataV2FieldType.DateTime,
        _ => type,
    };
}
