// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.Infrastructure;

namespace Honua.Db.Databricks.Features.FeatureStore.Services;

internal sealed class DatabricksLayerQuery
{
    public required DatabricksLayerMapping Mapping { get; init; }
    public required DatabricksSqlStatement Statement { get; init; }
    public DataConnection? DataConnection { get; init; }
    public string? RequiredConnectionId { get; init; }

    internal DatabricksConnectionTarget ConnectionTarget => new(DataConnection, RequiredConnectionId);
}

internal interface IDatabricksFeatureDataAccess
{
    Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        DatabricksLayerQuery request,
        CancellationToken cancellationToken);

    Task<long> ExecuteCountAsync(
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken,
        DataConnection? dataConnection = null);

    Task<long> ExecuteCountAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
        => ExecuteCountAsync(statement, cancellationToken, connectionTarget.Connection);

    Task<FeatureExtent?> ExecuteExtentAsync(
        DatabricksLayerQuery request,
        CancellationToken cancellationToken);

    Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken,
        DataConnection? dataConnection = null);

    Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
        => ExecuteObjectIdsAsync(statement, cancellationToken, connectionTarget.Connection);

    Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsAsync(
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken,
        DataConnection? dataConnection = null);

    Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
        => ExecuteStatisticsAsync(statement, cancellationToken, connectionTarget.Connection);
}

internal sealed class DatabricksFeatureDataAccess : IDatabricksFeatureDataAccess
{
    private readonly DatabricksStatementClient _client;

    public DatabricksFeatureDataAccess(DatabricksStatementClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        DatabricksLayerMapping mapping,
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken)
        => ExecuteSelectAsync(
            new DatabricksLayerQuery { Mapping = mapping, Statement = statement },
            cancellationToken);

    public async Task<ImmutableArray<Feature>> ExecuteSelectAsync(
        DatabricksLayerQuery request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Mapping);
        var resultSet = await _client.ExecuteAsync(request.Statement, request.ConnectionTarget, cancellationToken).ConfigureAwait(false);

        var idIndex = IndexOf(resultSet.Columns, DatabricksFeatureQueryBuilder.IdColumn);
        var geomIndex = IndexOf(resultSet.Columns, DatabricksFeatureQueryBuilder.GeometryHexColumn);
        var systemIndices = new SystemColumnIndices(idIndex, geomIndex);

        var builder = ImmutableArray.CreateBuilder<Feature>(resultSet.Rows.Count);
        foreach (var row in resultSet.Rows)
        {
            var id = idIndex >= 0 && idIndex < row.Length ? ReadId(row[idIndex]) : 0;
            var geometry = geomIndex >= 0 && geomIndex < row.Length ? DecodeWkbHex(row[geomIndex]) : null;
            var attributes = ProjectAttributes(resultSet, row, systemIndices);
            builder.Add(Feature.Create(id, geometry, attributes));
        }

        return builder.ToImmutable();
    }

    public Task<long> ExecuteCountAsync(
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken,
        DataConnection? dataConnection = null)
        => ExecuteCountAsync(statement, new DatabricksConnectionTarget(dataConnection), cancellationToken);

    public async Task<long> ExecuteCountAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        var resultSet = await _client.ExecuteAsync(statement, connectionTarget, cancellationToken).ConfigureAwait(false);
        if (resultSet.Rows.Count == 0 || resultSet.Rows[0].Length == 0)
        {
            return 0;
        }

        return ReadId(resultSet.Rows[0][0]);
    }

    public Task<FeatureExtent?> ExecuteExtentAsync(
        DatabricksLayerMapping mapping,
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken)
        => ExecuteExtentAsync(
            new DatabricksLayerQuery { Mapping = mapping, Statement = statement },
            cancellationToken);

    public async Task<FeatureExtent?> ExecuteExtentAsync(
        DatabricksLayerQuery request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Mapping);
        var resultSet = await _client.ExecuteAsync(request.Statement, request.ConnectionTarget, cancellationToken).ConfigureAwait(false);
        if (resultSet.Rows.Count == 0 || resultSet.Rows[0].Length < 4)
        {
            return null;
        }

        var row = resultSet.Rows[0];
        if (TryReadDouble(row[0], out var minX)
            && TryReadDouble(row[1], out var minY)
            && TryReadDouble(row[2], out var maxX)
            && TryReadDouble(row[3], out var maxY))
        {
            return FeatureExtent.Create(minX, minY, maxX, maxY, request.Mapping.Srid);
        }

        return null;
    }

    public Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken,
        DataConnection? dataConnection = null)
        => ExecuteObjectIdsAsync(statement, new DatabricksConnectionTarget(dataConnection), cancellationToken);

    public async Task<ImmutableArray<long>> ExecuteObjectIdsAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        var resultSet = await _client.ExecuteAsync(statement, connectionTarget, cancellationToken).ConfigureAwait(false);
        if (resultSet.Rows.Count == 0)
        {
            return ImmutableArray<long>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<long>(resultSet.Rows.Count);
        builder.AddRange(resultSet.Rows.Where(row => row.Length > 0).Select(row => ReadId(row[0])));

        return builder.ToImmutable();
    }

    public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsAsync(
        DatabricksSqlStatement statement,
        CancellationToken cancellationToken,
        DataConnection? dataConnection = null)
        => ExecuteStatisticsAsync(statement, new DatabricksConnectionTarget(dataConnection), cancellationToken);

    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        var resultSet = await _client.ExecuteAsync(statement, connectionTarget, cancellationToken).ConfigureAwait(false);
        if (resultSet.Rows.Count == 0)
        {
            return ImmutableArray<IReadOnlyDictionary<string, object?>>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>(resultSet.Rows.Count);
        foreach (var row in resultSet.Rows)
        {
            var dict = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < resultSet.Columns.Count && i < row.Length; i++)
            {
                dict[resultSet.Columns[i]] = ProjectValue(row[i], GetColumnType(resultSet.ColumnTypes, i));
            }

            builder.Add(dict.ToImmutable());
        }

        return builder.ToImmutable();
    }

    private readonly record struct SystemColumnIndices(int IdIndex, int GeomIndex);

    private static ImmutableDictionary<string, object?> ProjectAttributes(
        DatabricksResultSet resultSet,
        JsonElement[] row,
        SystemColumnIndices indices)
    {
        var columns = resultSet.Columns;
        if (columns.Count == 0)
        {
            return ImmutableDictionary<string, object?>.Empty;
        }

        var builder = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < columns.Count && i < row.Length; i++)
        {
            if (i == indices.IdIndex || i == indices.GeomIndex)
            {
                continue;
            }

            builder[columns[i]] = ProjectValue(row[i], GetColumnType(resultSet.ColumnTypes, i));
        }

        return builder.ToImmutable();
    }

    private static string? GetColumnType(IReadOnlyList<string?>? columnTypes, int index)
        => columnTypes is not null && index < columnTypes.Count ? columnTypes[index] : null;

    private static object? ProjectValue(JsonElement value, string? typeName)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => CoerceStringValue(value.GetString(), typeName),
            JsonValueKind.Number when value.TryGetInt64(out var asLong) => asLong,
            JsonValueKind.Number when value.TryGetDouble(out var asDouble) => asDouble,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => value.GetRawText(),
        };
    }

    private static object? CoerceStringValue(string? text, string? typeName)
    {
        if (text is null || string.IsNullOrWhiteSpace(typeName))
        {
            return text;
        }

        return NormalizeTypeName(typeName) switch
        {
            "BYTE" or "TINYINT" or "SHORT" or "SMALLINT" or "INT" or "INTEGER"
                when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue) => intValue,
            "LONG" or "BIGINT"
                when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue) => longValue,
            "FLOAT"
                when float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var floatValue) && float.IsFinite(floatValue) => floatValue,
            "DOUBLE"
                when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) && double.IsFinite(doubleValue) => doubleValue,
            "DECIMAL"
                when decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var decimalValue) => decimalValue,
            "BOOLEAN"
                when bool.TryParse(text, out var boolValue) => boolValue,
            _ => text,
        };
    }

    private static string NormalizeTypeName(string typeName)
    {
        var trimmed = typeName.Trim();
        var parenIndex = trimmed.IndexOf('(');
        if (parenIndex > 0)
        {
            trimmed = trimmed[..parenIndex].TrimEnd();
        }

        return trimmed.ToUpperInvariant();
    }

    private static long ReadId(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var asLong) => asLong,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => throw new InvalidOperationException(
                $"Databricks query returned a NULL or non-integer identifier/count value (kind: {value.ValueKind})."),
        };

    private static bool TryReadDouble(JsonElement value, out double result)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetDouble(out result) && double.IsFinite(result):
                return true;
            case JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result) && double.IsFinite(result):
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static byte[]? DecodeWkbHex(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var hex = value.GetString();
        if (string.IsNullOrEmpty(hex))
        {
            return null;
        }

        // Tolerate an optional 0x / 0X prefix and odd whitespace from the warehouse.
        var span = hex.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        if (span.Length == 0 || (span.Length % 2) != 0)
        {
            return null;
        }

        return Convert.FromHexString(span);
    }

    private static int IndexOf(IReadOnlyList<string> columns, string name)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            if (columns[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}
