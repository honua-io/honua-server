// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Microsoft.Data.SqlClient;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal sealed record SqlServerEditLayer(SqlServerLayerMapping Mapping, IReadOnlyList<string> Attributes, SqlFragment? Policy);

internal sealed record SqlServerEditOptions(int CommandTimeout, ImmutableArray<FeatureEditPrecondition> Preconditions);

internal sealed class SqlServerRowEditor(SqlTransaction transaction, SqlServerEditOptions options, SqlServerEditLayer layer)
{
    private string VisibleRow
    {
        get
        {
            var sb = new StringBuilder();
            AppendVisibleRow(sb, layer);
            return sb.ToString();
        }
    }

    internal async Task<EditOperationResult> ApplyAsync(
        FeatureEditOperation operation, CancellationToken ct)
    {
        var id = GetObjectId(operation);
        if (await CheckPreconditionsAsync(operation, ct) is { } earlyResult)
        {
            return earlyResult;
        }
        var delete = operation.Kind == FeatureEditOperationKind.Delete;
        await using var command = CreateCommand(id);
        var key = layer.Mapping.QuotedPrimaryKeyColumn;
        var table = layer.Mapping.QuotedTableReference;
        var output = $"OUTPUT {(delete ? "DELETED" : "INSERTED")}.{key} INTO @edited";
        string sql;
        if (delete)
        {
            sql = $"DELETE FROM {table} {output} WHERE {VisibleRow}";
        }
        else
        {
            var columns = BuildValues(command, operation);
            if (columns == null)
            {
                return EditOperationResult.Failure("The edit contains an invalid column or value.");
            }
            if (operation.Kind == FeatureEditOperationKind.Update && columns.Count == 0)
            {
                return await ReadLockedAsync(id, ct) == null ? Unavailable(id) : EditOperationResult.Success(id);
            }
            sql = operation.Kind == FeatureEditOperationKind.Create
                ? InsertStatement(columns, output)
                : UpdateStatement(columns, output);
        }

        command.CommandText = BuildMutationBatchSql(sql);
        return await ExecuteCheckedAsync(command, operation, ct);
    }

    private string InsertStatement(Dictionary<string, string> columns, string output)
    {
        var table = layer.Mapping.QuotedTableReference;
        return columns.Count == 0 ? $"INSERT INTO {table} {output} DEFAULT VALUES"
            : $"INSERT INTO {table} ({string.Join(", ", columns.Keys)}) {output} VALUES ({string.Join(", ", columns.Values)})";
    }

    private string UpdateStatement(Dictionary<string, string> columns, string output)
    {
        var assignments = string.Join(", ", columns.Select(pair => $"{pair.Key} = {pair.Value}"));
        return $"UPDATE {layer.Mapping.QuotedTableReference} SET {assignments} {output} WHERE {VisibleRow}";
    }

    private static long GetObjectId(FeatureEditOperation operation) =>
        operation.ObjectId ?? operation.Feature?.Id ?? throw new ArgumentException("The edit has no object ID.");

    private async Task<EditOperationResult?> CheckPreconditionsAsync(
        FeatureEditOperation operation, CancellationToken ct)
    {
        var id = GetObjectId(operation);
        foreach (var precondition in options.Preconditions)
        {
            if (precondition.ObjectId != id)
            {
                continue;
            }
            var current = await ReadLockedAsync(id, ct);
            if (precondition.ExpectedRowAbsent && current == null && operation.Kind == FeatureEditOperationKind.Delete)
            {
                return EditOperationResult.Success(id);
            }
            if (precondition.ExpectedRowAbsent || current == null ||
                !string.Equals(precondition.ExpectedStateToken, FeatureStateToken.Compute(current.Value), StringComparison.Ordinal))
            {
                return EditOperationResult.PreconditionFailed(id);
            }
        }
        return null;
    }

    private async Task<EditOperationResult> ExecuteCheckedAsync(SqlCommand command, FeatureEditOperation operation, CancellationToken ct)
    {
        var result = await command.ExecuteScalarAsync(ct);
        if (result is null or DBNull)
        {
            return Unavailable(GetObjectId(operation));
        }
        var editedId = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        if (operation.Kind != FeatureEditOperationKind.Delete && layer.Policy != null)
        {
            command.Parameters["@id"].Value = editedId;
            command.CommandText = BuildVisibilityCheckSql(layer);
            if (await command.ExecuteScalarAsync(ct) == null)
            {
                return Unavailable(GetObjectId(operation));
            }
        }
        return EditOperationResult.Success(editedId);
    }

    private static EditOperationResult Unavailable(long id)
        => EditOperationResult.Failure("The feature is unavailable for this edit.", objectId: id);

    private SqlCommand CreateCommand(long id)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = options.CommandTimeout;
        command.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        if (layer.Policy != null)
        {
            for (var index = 0; index < layer.Policy.Parameters.Count; ++index)
            {
                command.Parameters.AddWithValue("@p" + index.ToString(CultureInfo.InvariantCulture), layer.Policy.Parameters[index] ?? DBNull.Value);
            }
        }
        return command;
    }

    private async Task<Feature?> ReadLockedAsync(long id, CancellationToken ct)
    {
        await using var command = CreateCommand(id);
        command.CommandText = BuildReadLockedSql(layer);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        var values = ReadFeatureRow(id, reader);
        return values;
    }

    internal static string BuildMutationBatchSql(string mutationSql)
    {
        var sb = new StringBuilder();
        sb.Append("DECLARE @edited TABLE (id bigint); ");
        sb.Append(mutationSql);
        sb.Append("; SELECT id FROM @edited;");
        return sb.ToString();
    }

    internal static string BuildVisibilityCheckSql(SqlServerEditLayer layer)
    {
        var sb = new StringBuilder();
        sb.Append("SELECT 1 FROM ");
        sb.Append(layer.Mapping.QuotedTableReference);
        sb.Append(" WITH (UPDLOCK,HOLDLOCK) WHERE ");
        AppendVisibleRow(sb, layer);
        return sb.ToString();
    }

    internal static string BuildReadLockedSql(SqlServerEditLayer layer)
    {
        var sb = new StringBuilder();
        sb.Append("SELECT ");
        if (layer.Mapping.QuotedGeometryColumn is { } geometryColumn)
        {
            sb.Append(geometryColumn);
            sb.Append(".STAsBinary()");
        }
        else
        {
            sb.Append("NULL");
        }

        foreach (var attribute in layer.Attributes)
        {
            sb.Append(", ");
            sb.Append(SqlServerIdentifier.QuoteAttribute(attribute));
        }

        sb.Append(" FROM ");
        sb.Append(layer.Mapping.QuotedTableReference);
        sb.Append(" WITH (UPDLOCK,HOLDLOCK) WHERE ");
        AppendVisibleRow(sb, layer);
        return sb.ToString();
    }

    private static void AppendVisibleRow(StringBuilder sb, SqlServerEditLayer layer)
    {
        sb.Append(layer.Mapping.QuotedPrimaryKeyColumn);
        sb.Append(" = @id");
        if (layer.Policy != null)
        {
            sb.Append(" AND (");
            sb.Append(layer.Policy.Sql);
            sb.Append(')');
        }
    }

    internal static Feature ReadFeatureRow(long id, IDataRecord reader)
    {
        var values = ImmutableDictionary.CreateBuilder<string, object?>();
        for (var index = 1; index < reader.FieldCount; ++index)
        {
            values[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
        }
        return Feature.Create(id, reader.IsDBNull(0) ? null : (byte[])reader.GetValue(0), values.ToImmutable());
    }

    private Dictionary<string, string>? BuildValues(SqlCommand command, FeatureEditOperation operation)
        => BuildValues(command, layer, operation);

    internal static Dictionary<string, string>? BuildValues(
        SqlCommand command, SqlServerEditLayer layer, FeatureEditOperation operation)
    {
        var feature = operation.Feature ?? throw new ArgumentException("The edit has no feature.");
        var create = operation.Kind == FeatureEditOperationKind.Create;
        var columns = TryAddAttributeValues(command, layer, operation);
        if (columns is null)
        {
            return null;
        }
        if (create && feature.Id > 0)
        {
            columns.Add(layer.Mapping.QuotedPrimaryKeyColumn, "@id");
        }
        if (layer.Mapping.QuotedGeometryColumn is { } geo && (feature.Geometry != null || (!create && !feature.PreserveOmittedGeometry)))
        {
            columns.Add(geo, BindGeometry(command, layer.Mapping, feature.Geometry));
        }
        else if (feature.Geometry != null)
        {
            return null;
        }
        return columns;
    }

    private static Dictionary<string, string>? TryAddAttributeValues(
        SqlCommand command, SqlServerEditLayer layer, FeatureEditOperation operation)
    {
        var feature = operation.Feature!.Value;
        var values = GetAttributeValues(layer, feature);
        if (values == null)
        {
            return null;
        }
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in layer.Attributes)
        {
            if (!values.TryGetValue(name, out var raw) && ShouldSkipOmittedAttribute(feature, name, operation.Kind))
            {
                continue;
            }
            var dbValue = TryToDbValue(raw);
            if (dbValue is null)
            {
                return null;
            }
            if (dbValue == DBNull.Value)
            {
                columns.Add(SqlServerIdentifier.QuoteAttribute(name), "NULL");
                continue;
            }
            var parameter = "@v" + columns.Count.ToString(CultureInfo.InvariantCulture);
            columns.Add(SqlServerIdentifier.QuoteAttribute(name), parameter);
            command.Parameters.AddWithValue(parameter, dbValue);
        }
        return columns;
    }

    internal static bool ShouldSkipOmittedAttribute(Feature feature, string name, FeatureEditOperationKind kind)
    {
        if (kind == FeatureEditOperationKind.Create)
        {
            return true;
        }
        if (!feature.PreservedAttributeNames.IsDefaultOrEmpty &&
            feature.PreservedAttributeNames.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }
        return feature.PreserveOmittedMaskedAttributes &&
            (feature.ExplicitAttributeRemovals.IsDefaultOrEmpty ||
                !feature.ExplicitAttributeRemovals.Contains(name, StringComparer.OrdinalIgnoreCase));
    }

    private static Dictionary<string, object?>? GetAttributeValues(SqlServerEditLayer layer, Feature feature)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in feature.Attributes)
        {
            if (string.Equals(pair.Key, layer.Mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue; // The protocol has already resolved the object ID.
            }
            if (!layer.Attributes.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) || !values.TryAdd(pair.Key, pair.Value))
            {
                return null;
            }
        }
        return values;
    }

    internal static string BindGeometry(SqlCommand command, SqlServerLayerMapping mapping, byte[]? geometry)
    {
        if (geometry == null)
        {
            return "NULL";
        }
        var wkb = SqlServerGeographyWinding.NormalizeTo2dWkb(geometry, mapping.GeometryColumnType);
        command.Parameters.Add("@shape", SqlDbType.VarBinary, -1).Value = WkbSridNormalizer.RemoveEmbeddedSrid(wkb);
        command.Parameters.Add("@srid", SqlDbType.Int).Value = mapping.Srid ?? 0;
        return $"{mapping.GeometryTypeToken}::STGeomFromWKB(@shape,@srid)";
    }

    internal static object? TryToDbValue(object? value) => value switch
    {
        null => DBNull.Value,
        JsonElement { ValueKind: JsonValueKind.Null } => DBNull.Value,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString()!,
        JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt64(out var integer) => integer,
        JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetDecimal(out var dec) && (dec != 0m || json.GetDouble() == 0d) => dec,
        JsonElement { ValueKind: JsonValueKind.Number } json => json.GetDouble(),
        JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } json => json.GetBoolean(),
        JsonElement => null,
        _ => value
    };
}
