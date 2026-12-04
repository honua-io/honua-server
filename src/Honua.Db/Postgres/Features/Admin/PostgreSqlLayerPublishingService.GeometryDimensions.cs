// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private const int DimensionSampleRows = 1000;

    private sealed record SourceGeometryColumn
    {
        public required NpgsqlConnection Connection { get; init; }

        public required string Schema { get; init; }

        public required string Table { get; init; }

        public string? Column { get; init; }
    }

    // A layer has z or m exactly when its geometry column does: the column's type modifier when it
    // declares one, otherwise the stored geometries. Only a column with neither keeps the request's flags.
    private static async Task ApplySourceDimensionsAsync(
        LayerPublishRequest request,
        SourceGeometryColumn source,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source.Column))
        {
            return;
        }

        var relation = $"{SqlIdentifier.QuoteIdentifier(source.Schema)}.{SqlIdentifier.QuoteIdentifier(source.Table)}";
        await using var command = new NpgsqlCommand(DimensionProbeSql(relation, source.Column), source.Connection);
        command.Parameters.AddWithValue("@relation", relation);
        command.Parameters.AddWithValue("@column", source.Column);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (!reader.IsDBNull(0))
        {
            var declared = reader.GetString(0).ToUpperInvariant();
            request.HasZ = declared.EndsWith('Z') || declared.EndsWith("ZM", StringComparison.Ordinal);
            request.HasM = declared.EndsWith('M');
        }
        else if (!reader.IsDBNull(1))
        {
            request.HasZ = reader.GetBoolean(1);
            request.HasM = reader.GetBoolean(2);
        }
    }

    private static string DimensionProbeSql(string relation, string column)
    {
        var quotedColumn = SqlIdentifier.QuoteIdentifier(column);
        return $"""
            SELECT
                (SELECT postgis_typmod_type(a.atttypmod)
                 FROM pg_attribute a
                 WHERE a.attrelid = to_regclass(@relation) AND a.attname = @column AND a.atttypmod <> -1),
                bool_or(ST_Zmflag(sample.geom) IN (2, 3)),
                bool_or(ST_Zmflag(sample.geom) IN (1, 3))
            FROM (
                SELECT {quotedColumn}::geometry AS geom
                FROM {relation}
                WHERE {quotedColumn} IS NOT NULL
                LIMIT {DimensionSampleRows}
            ) AS sample;
            """;
    }
}
