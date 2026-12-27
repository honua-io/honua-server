// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using Honua.Core.Exceptions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Admin;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// When a read fails with an error that a source schema mismatch produces, the published columns are compared
// with the source table's current catalog entry, and a mismatch becomes an error that names the layer and the
// columns the caller may see.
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

    // The fields the caller's read hides, kept from before the read leases a connection: resolving them after the
    // read fails would wait for a second connection slot while the read still holds its own.
    private ImmutableArray<string>? _driftHiddenFields;

    private FeatureQuery RememberDriftHiddenFields(FeatureQuery securedQuery)
    {
        _driftHiddenFields = securedQuery.EnforcedMaskedFields ?? ImmutableArray<string>.Empty;
        return securedQuery;
    }

    // Columns are named only when the caller's hidden fields are known, so an unsecured read names none.
    private string[] CallerVisibleColumns(IEnumerable<string> drifted)
        => _driftHiddenFields is { } masked
            ? [.. drifted.Except(masked.Concat(_resource.HiddenSchemaFieldNames()), StringComparer.OrdinalIgnoreCase)]
            : [];

    // The failed read's own connection, so the check never waits for a second connection slot.
    private sealed record SchemaDriftProbe(NpgsqlConnection Connection, NpgsqlTransaction? Transaction);

    internal sealed record SourceChangeTarget(ILayerSourceChangeLog Log, int StorageLayerId);

    internal SourceChangeTarget? SourceChanges { get; init; }

    private async Task ThrowIfSchemaDriftAsync(PostgresException exception, SchemaDriftProbe probe, CancellationToken cancellationToken)
    {
        if (IsPossibleSchemaDrift(exception)
            && await DescribeSchemaDriftAsync(probe, cancellationToken).ConfigureAwait(false) is { } drift)
        {
            await RecordSourceChangeAsync(drift, cancellationToken).ConfigureAwait(false);
            throw SourceSchemaDriftException.ForColumns(drift with { Columns = CallerVisibleColumns(drift.Columns) }, exception);
        }
    }

    // Administrators read the record, so it names every changed column, including those masked from the caller.
    // Recording is best effort: the reader still reports the changed source when the record cannot be written.
    private async Task RecordSourceChangeAsync(SourceSchemaDrift drift, CancellationToken cancellationToken)
    {
        if (SourceChanges is not { } target)
        {
            return;
        }

        try
        {
            var change = new LayerSourceChange(target.StorageLayerId, drift.Columns) { SourceMissing = drift.SourceMissing };
            await target.Log.RecordAsync(change, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is DbException or InvalidOperationException or TimeoutException)
        {
            LogSourceChangeNotRecorded(_logger, LayerName, error);
        }
    }

    private const string SourceShapeSql = """
        SELECT to_regclass(@relation) IS NOT NULL,
               EXISTS (SELECT 1 FROM pg_catalog.pg_attribute
                       WHERE attrelid = to_regclass(@relation) AND attname = @geometry
                         AND attnum > 0 AND NOT attisdropped)
        """;

    // A failed statement aborts an open transaction, so read the catalogs outside it.
    private async Task<SourceSchemaDrift?> DescribeSchemaDriftAsync(SchemaDriftProbe probe, CancellationToken cancellationToken)
    {
        if (System.Transactions.Transaction.Current is not null)
        {
            return null;
        }

        try
        {
            if (probe.Transaction is null)
            {
                return await ReadDriftAsync(probe.Connection, cancellationToken).ConfigureAwait(false);
            }

            // Budgeted streams run inside a local transaction for SET LOCAL statement_timeout;
            // probe on a fresh non-transactional connection so drifted exports still report 502.
            await using var fresh = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return fresh.Transaction is null
                ? await ReadDriftAsync(fresh.Connection, cancellationToken).ConfigureAwait(false)
                : null;
        }
        catch (Exception check) when (check is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    private async Task<SourceSchemaDrift?> ReadDriftAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var (sourceExists, geometryExists) = await ReadSourceShapeAsync(connection, cancellationToken).ConfigureAwait(false);
        var attributes = sourceExists ? await DriftedAttributesAsync(connection, cancellationToken).ConfigureAwait(false) : [];
        string[] drifted = geometryExists || !sourceExists ? attributes : [.. attributes, _mapping.GeometryColumn!];
        if (sourceExists && drifted.Length == 0)
        {
            return null;
        }

        LogSourceSchemaDrift(_logger, LayerName, sourceExists ? string.Join(", ", drifted) : "the whole table");
        return new SourceSchemaDrift(LayerName, drifted) { SourceMissing = !sourceExists };
    }

    private string LayerName => _resource.Metadata.Title ?? _resource.Metadata.Name;

    // A key column that gained rows without a value cannot identify them, so the read stops and names the key.
    private long ReadKey(NpgsqlDataReader reader)
        => reader.IsDBNull(0) ? throw MissingSourceKey() : reader.GetInt64(0);

    // The point renderer needs key order only. Keep the cast and report missing keys,
    // but return SQL NULL for valid keys so they carry no value bytes on the wire.
    private string RasterPointKeyCheck => $"CASE WHEN {_primaryKeyColumn}::bigint IS NULL THEN TRUE END AS missing_key";

    private void ValidateRasterPointKey(NpgsqlDataReader reader)
    {
        if (!reader.IsDBNull(0))
        {
            throw MissingSourceKey();
        }
    }

    private SourceSchemaDriftException MissingSourceKey()
        => SourceSchemaDriftException.ForMissingKeys(LayerName, _mapping.PrimaryKeyColumn);

    private async Task<(bool SourceExists, bool GeometryExists)> ReadSourceShapeAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SourceShapeSql, connection);
        command.Parameters.AddWithValue("relation", _qualifiedTableName);
        command.Parameters.AddWithValue("geometry", _mapping.GeometryColumn ?? string.Empty);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetBoolean(0), string.IsNullOrWhiteSpace(_mapping.GeometryColumn) || reader.GetBoolean(1));
    }

    private async Task<string[]> DriftedAttributesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = SourceRelationColumns.CreateCommand(
            connection, new SourceRelationName(_mapping.SchemaName ?? "public", _mapping.TableName), transaction: null);
        var current = (await SourceRelationColumns.ReadAsync(command, cancellationToken).ConfigureAwait(false))
            .ToDictionary(column => column.Name, column => column.DataType, StringComparer.Ordinal);
        if (_mapping.StoresAttributesAsDocument)
        {
            var attributesColumn = _mapping.AttributesColumn!;
            return !current.TryGetValue(attributesColumn, out var attributesType)
                || PublishFieldTypePolicy.ChangesTypeFamily(MetadataV2FieldType.Json, attributesType)
                ? [attributesColumn]
                : [];
        }

        return _resource.SchemaFields
            .Where(field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Where(MapsToSourceColumn)
            .Where(field => !current.TryGetValue(SourceColumnOf(field), out var dataType)
                || PublishFieldTypePolicy.ChangesTypeFamily(field.Type, dataType))
            .Select(field => field.Name)
            .ToArray();
    }

    [LoggerMessage(
        EventId = 7144,
        Level = LogLevel.Error,
        Message = "Layer '{LayerName}' cannot be read: its source table no longer matches the publication "
            + "(changed or missing: {Columns}). Restore the source or refresh the layer.")]
    private static partial void LogSourceSchemaDrift(ILogger logger, string layerName, string columns);

    [LoggerMessage(
        EventId = 7145,
        Level = LogLevel.Warning,
        Message = "Layer '{LayerName}' has a changed source table, but the change could not be recorded for administrators.")]
    private static partial void LogSourceChangeNotRecorded(ILogger logger, string layerName, Exception error);
}
