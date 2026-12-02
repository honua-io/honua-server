// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal sealed class SqlServerRowEditor(
    SqlConnection connection, SqlTransaction transaction, int timeout, SqlServerLayerMapping mapping,
    IReadOnlyList<string> attributes, SqlFragment? policy)
{
    private string VisibleRow => $"{mapping.QuotedPrimaryKeyColumn} = @id" +
        (policy == null ? string.Empty : $" AND ({policy.Sql})");

    internal async Task<EditOperationResult> ApplyAsync(
        FeatureEditOperation operation, ImmutableArray<FeatureEditPrecondition> preconditions, CancellationToken ct)
    {
        var create = operation.Kind == FeatureEditOperationKind.Create;
        var delete = operation.Kind == FeatureEditOperationKind.Delete;
        var id = operation.ObjectId ?? operation.Feature?.Id ?? throw new ArgumentException("The edit has no object ID.");
        foreach (var precondition in preconditions)
        {
            if (precondition.ObjectId != id)
            {
                continue;
            }
            var current = await ReadLockedAsync(id, ct);
            if (precondition.ExpectedRowAbsent && current == null && delete)
            {
                return EditOperationResult.Success(id);
            }
            if (precondition.ExpectedRowAbsent || current == null ||
                !string.Equals(precondition.ExpectedStateToken, FeatureStateToken.Compute(current.Value), StringComparison.Ordinal))
            {
                return EditOperationResult.PreconditionFailed(id);
            }
        }

        await using var command = CreateCommand(id);
        var key = mapping.QuotedPrimaryKeyColumn;
        var table = mapping.QuotedTableReference;
        var output = $"OUTPUT {(delete ? "DELETED" : "INSERTED")}.{key} INTO @edited";
        string sql;
        if (delete)
        {
            sql = $"DELETE FROM {table} {output} WHERE {VisibleRow}";
        }
        else
        {
            var feature = operation.Feature ?? throw new ArgumentException("The edit has no feature.");
            var columns = BuildValues(command, feature, create);
            if (columns == null)
            {
                return EditOperationResult.Failure("The edit contains an invalid column or value.");
            }
            if (create)
            {
                sql = columns.Count == 0 ? $"INSERT INTO {table} {output} DEFAULT VALUES"
                    : $"INSERT INTO {table} ({string.Join(", ", columns.Keys)}) {output} VALUES ({string.Join(", ", columns.Values)})";
            }
            else if (columns.Count == 0)
            {
                return await ReadLockedAsync(id, ct) == null ? Unavailable(id) : EditOperationResult.Success(id);
            }
            else
            {
                var assignments = string.Join(", ", columns.Select(pair => $"{pair.Key} = {pair.Value}"));
                sql = $"UPDATE {table} SET {assignments} {output} WHERE {VisibleRow}";
            }
        }

        command.CommandText = $"DECLARE @edited TABLE (id bigint); {sql}; SELECT id FROM @edited;";
        var result = await command.ExecuteScalarAsync(ct);
        if (result is null or DBNull)
        {
            return Unavailable(id);
        }
        var editedId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        if (!delete && policy != null)
        {
            command.Parameters["@id"].Value = editedId;
            command.CommandText = $"SELECT 1 FROM {table} WITH (UPDLOCK,HOLDLOCK) WHERE {VisibleRow}";
            if (await command.ExecuteScalarAsync(ct) == null)
            {
                return Unavailable(id);
            }
        }
        return EditOperationResult.Success(editedId);
    }

    private static EditOperationResult Unavailable(long id)
        => EditOperationResult.Failure("The feature is unavailable for this edit.", objectId: id);

    private SqlCommand CreateCommand(long id)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = timeout;
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        if (policy != null)
        {
            for (var index = 0; index < policy.Parameters.Count; ++index)
            {
                command.Parameters.AddWithValue("@p" + index.ToString(CultureInfo.InvariantCulture), policy.Parameters[index] ?? DBNull.Value);
            }
        }
        return command;
    }

    private async Task<Feature?> ReadLockedAsync(long id, CancellationToken ct)
    {
        await using var command = CreateCommand(id);
        var columns = attributes.Select(SqlServerIdentifier.QuoteAttribute);
        var geometry = mapping.QuotedGeometryColumn is { } name ? $"{name}.STAsBinary()" : "NULL";
        command.CommandText = $"SELECT {string.Join(", ", columns.Prepend(geometry))} FROM {mapping.QuotedTableReference} WITH (UPDLOCK,HOLDLOCK) WHERE {VisibleRow}";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        var values = ImmutableDictionary.CreateBuilder<string, object?>();
        for (var index = 0; index < attributes.Count; ++index)
        {
            values[attributes[index]] = reader.IsDBNull(index + 1) ? null : reader.GetValue(index + 1);
        }
        return Feature.Create(id, reader.IsDBNull(0) ? null : (byte[])reader.GetValue(0), values.ToImmutable());
    }

    private Dictionary<string, string>? BuildValues(SqlCommand command, Feature feature, bool create)
    {
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in feature.Attributes)
        {
            if (string.Equals(pair.Key, mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue; // The protocol has already resolved the object ID.
            }
            if (!attributes.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) || !values.TryAdd(pair.Key, pair.Value))
            {
                return null;
            }
        }
        foreach (var name in attributes)
        {
            if (!values.TryGetValue(name, out var raw) &&
                (create || ((feature.PreserveOmittedMaskedAttributes ||
                    (!feature.PreservedAttributeNames.IsDefaultOrEmpty && feature.PreservedAttributeNames.Contains(name, StringComparer.OrdinalIgnoreCase))) &&
                    (feature.ExplicitAttributeRemovals.IsDefaultOrEmpty || !feature.ExplicitAttributeRemovals.Contains(name, StringComparer.OrdinalIgnoreCase)))))
            {
                continue;
            }
            var parameter = "@v" + columns.Count.ToString(CultureInfo.InvariantCulture);
            columns.Add(SqlServerIdentifier.QuoteAttribute(name), parameter);
            command.Parameters.AddWithValue(parameter, ToDbValue(raw));
        }
        if (create && feature.Id > 0)
        {
            columns.Add(mapping.QuotedPrimaryKeyColumn, "@id");
        }
        if (mapping.QuotedGeometryColumn is { } geo && (feature.Geometry != null || (!create && !feature.PreserveOmittedGeometry)))
        {
            if (feature.Geometry == null)
            {
                columns.Add(geo, "NULL");
            }
            else
            {
                var wkb = mapping.GeometryColumnType == SqlServerGeometryColumnType.Geography
                    ? SqlServerGeographyWinding.NormalizeToCcwExterior(feature.Geometry)
                    : SqlServerGeographyWinding.NormalizeToPlainWkb(feature.Geometry);
                command.Parameters.Add("@shape", SqlDbType.VarBinary, -1).Value = WkbSridNormalizer.RemoveEmbeddedSrid(wkb);
                command.Parameters.Add("@srid", SqlDbType.Int).Value = mapping.Srid ?? 0;
                columns.Add(geo, $"{mapping.GeometryTypeToken}::STGeomFromWKB(@shape,@srid)");
            }
        }
        else if (feature.Geometry != null)
        {
            return null;
        }
        return columns;
    }

    private static object ToDbValue(object? value) => value switch
    {
        null => DBNull.Value,
        JsonElement { ValueKind: JsonValueKind.Null } => DBNull.Value,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString()!,
        JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt64(out var integer) => integer,
        JsonElement { ValueKind: JsonValueKind.Number } json => json.GetDecimal(),
        JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } json => json.GetBoolean(),
        JsonElement => throw new NotSupportedException("A SQL Server field requires a scalar value."),
        _ => value
    };
}
