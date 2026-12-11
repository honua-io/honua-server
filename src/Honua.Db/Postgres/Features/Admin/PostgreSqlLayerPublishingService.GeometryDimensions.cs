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

        public bool IsManagedStore { get; init; }
    }

    // A source-backed layer exposes the geometry column's dimensions and refuses explicit hasZ/hasM
    // requests that the 2D source cannot satisfy. A managed-store layer stores edits in the generic
    // features table, so explicit hasZ/hasM flags are preserved alongside any source dimensions.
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
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            || ReadSourceDimensions(reader) is not { } sourceDimensions)
        {
            return;
        }

        ApplyDimensionsToRequest(request, source, sourceDimensions);
    }

    private readonly record struct GeometryDimensionFlags
    {
        public required bool HasZ { get; init; }
        public required bool HasM { get; init; }
    }

    private static GeometryDimensionFlags? ReadSourceDimensions(NpgsqlDataReader reader)
    {
        if (!reader.IsDBNull(0))
        {
            var declared = reader.GetString(0).ToUpperInvariant();
            return new GeometryDimensionFlags
            {
                HasZ = declared.EndsWith('Z') || declared.EndsWith("ZM", StringComparison.Ordinal),
                HasM = declared.EndsWith('M')
            };
        }

        return reader.IsDBNull(1)
            ? null
            : new GeometryDimensionFlags { HasZ = reader.GetBoolean(1), HasM = reader.GetBoolean(2) };
    }

    private static void ApplyDimensionsToRequest(
        LayerPublishRequest request,
        SourceGeometryColumn source,
        GeometryDimensionFlags sourceDimensions)
    {
        if (source.IsManagedStore)
        {
            request.HasZ |= sourceDimensions.HasZ;
            request.HasM |= sourceDimensions.HasM;
            return;
        }

        var missingZ = request.HasZ && !sourceDimensions.HasZ;
        var missingM = request.HasM && !sourceDimensions.HasM;
        if (missingZ || missingM)
        {
            var (flags, ordinates) = (missingZ, missingM) switch
            {
                (true, true) => ("hasZ and hasM were", "Z or M"),
                (true, false) => ("hasZ was", "Z"),
                _ => ("hasM was", "M")
            };
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"{flags} requested, but the published rows of geometry column '{source.Column}' have no {ordinates} values. "
                + "A source-backed layer serves stored dimensions: omit the flag or use storageMode 'managed'.");
        }

        request.HasZ = sourceDimensions.HasZ;
        request.HasM = sourceDimensions.HasM;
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
