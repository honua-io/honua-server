// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // A generic GEOMETRY column can hold several families. Choosing one type publishes
    // only that family, through a view the layer reads, so a second family can be its own layer.
    private const string MixedGeometryViewPrefix = "honua_mix_";

    private static bool IsGenericGeometryColumn(string? postgisType)
    {
        if (string.IsNullOrWhiteSpace(postgisType))
        {
            return false;
        }

        var normalized = postgisType.Trim()
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
        if (normalized.EndsWith("ZM", StringComparison.Ordinal))
        {
            normalized = normalized[..^2];
        }
        else if (normalized.EndsWith('Z') || normalized.EndsWith('M'))
        {
            normalized = normalized[..^1];
        }

        return normalized is "GEOMETRY" or "GEOMETRYCOLLECTION";
    }

    private static bool TryResolveMixedGeometryFamily(
        string? postgisType,
        string? requestedType,
        out string normalizedType,
        out string[] tokens)
    {
        normalizedType = string.Empty;
        tokens = [];
        if (!IsGenericGeometryColumn(postgisType) || string.IsNullOrWhiteSpace(requestedType))
        {
            return false;
        }

        try
        {
            normalizedType = NormalizeGeometryType(requestedType);
        }
        catch (LayerPublishingException)
        {
            return false;
        }

        return TryMixedGeometryTokens(normalizedType, out tokens);
    }

    private static bool TryMixedGeometryTokens(string normalizedType, out string[] tokens)
    {
        tokens = normalizedType switch
        {
            "Point" => ["POINT", "POINTZ", "POINTM", "POINTZM"],
            "MultiPoint" => ["MULTIPOINT", "MULTIPOINTZ", "MULTIPOINTM", "MULTIPOINTZM"],
            "LineString" => ["LINESTRING", "LINESTRINGZ", "LINESTRINGM", "LINESTRINGZM"],
            "MultiLineString" => ["MULTILINESTRING", "MULTILINESTRINGZ", "MULTILINESTRINGM", "MULTILINESTRINGZM"],
            "Polygon" => ["POLYGON", "POLYGONZ", "POLYGONM", "POLYGONZM"],
            "MultiPolygon" => ["MULTIPOLYGON", "MULTIPOLYGONZ", "MULTIPOLYGONM", "MULTIPOLYGONZM"],
            _ => []
        };
        return tokens.Length > 0;
    }

    private static string MixedGeometryViewName(string sourceTable, string normalizedType)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceTable)))[..12]
            .ToLowerInvariant();
        var name = $"{MixedGeometryViewPrefix}{hash}_{normalizedType.ToLowerInvariant()}";
        if (!SchemaSearchPath.IsValidIdentifier(name))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "The selected geometry type cannot be published from this table.");
        }

        return name;
    }

    private static async Task<bool> HasOtherGeometryFamiliesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string sourceTable,
        string geometryColumn,
        string[] tokens,
        CancellationToken cancellationToken)
    {
        var qualifiedSource = $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(sourceTable)}";
        var geometry = SqlIdentifier.QuoteIdentifier(geometryColumn);
        var sql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM {qualifiedSource}
                WHERE {geometry} IS NOT NULL
                  AND GeometryType({geometry}::geometry) <> ALL(@types)
            )
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("types", tokens);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is true;
    }

    private static async Task CreateMixedGeometryViewAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        string sourceTable,
        string viewName,
        string geometryColumn,
        string[] tokens,
        CancellationToken cancellationToken)
    {
        var qualifiedView = $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(viewName)}";
        var qualifiedSource = $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(sourceTable)}";
        var geometry = SqlIdentifier.QuoteIdentifier(geometryColumn);
        var sql = $"""
            CREATE OR REPLACE VIEW {qualifiedView} AS
            SELECT *
            FROM {qualifiedSource}
            WHERE {geometry} IS NOT NULL
              AND GeometryType({geometry}::geometry) IN ({GeometryTypeInList(tokens)})
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction)
        {
            CommandTimeout = 30
        };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string GeometryTypeInList(string[] tokens)
    {
        foreach (var token in tokens)
        {
            foreach (var character in token)
            {
                if (character is < 'A' or > 'Z')
                {
                    throw new InvalidOperationException("Geometry type token is not a PostGIS type name.");
                }
            }
        }

        return string.Join(", ", tokens.Select(token => $"'{token}'"));
    }
}
