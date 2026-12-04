// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// Staged rows are checked against the dataset's geometry contract before they reach the live table.
// A dataset keeps its geometry kind across append and replace; a change is refused with both kinds and
// the published layers named, and nothing is written.
internal static class ImportPublishedGeometryGuard
{
    internal sealed record StagedGeometry(string MetadataSchema, string Schema, string Table, string StagingTable)
    {
        internal string? LiveGeometryType { get; init; }
    }

    public static async Task ThrowIfContractChangesAsync(
        NpgsqlTransaction transaction,
        StagedGeometry staged,
        CancellationToken cancellationToken)
    {
        var layers = await PublishedImportLayers.ReadAsync(
            transaction, new(staged.MetadataSchema, staged.Schema, staged.Table), cancellationToken).ConfigureAwait(false);
        var problems = new List<string>();
        if (staged.LiveGeometryType is { } liveType)
        {
            var stagedFamilies = await ReadStagedFamiliesAsync(transaction, staged, cancellationToken).ConfigureAwait(false);
            var foreign = stagedFamilies.Where(family => family != Family(liveType)).ToArray();
            if (foreign.Length > 0)
            {
                problems.Add($"the file holds {string.Join(" and ", foreign.Select(Plural))}, but the dataset holds {Plural(Family(liveType))}");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidDataException(
                "Nothing was changed because " + string.Join("; ", problems) + Published(layers)
                + ". Import a file with the same geometry kind, or import it as a new dataset.");
        }
    }

    private static string Published(IReadOnlyList<PublishedImportLayers.Layer> layers)
        => layers.Count == 0
            ? string.Empty
            : $" (published as {string.Join(", ", layers.Select(layer => $"'{layer.Name}'"))})";

    private static async Task<List<string>> ReadStagedFamiliesAsync(
        NpgsqlTransaction transaction, StagedGeometry staged, CancellationToken cancellationToken)
    {
        var stagingTable = $"{SqlIdentifier.QuoteIdentifier(staged.Schema)}.{SqlIdentifier.QuoteIdentifier(staged.StagingTable)}";
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT CASE ST_GeometryType(geometry)
                WHEN 'ST_Point' THEN 'POINT' WHEN 'ST_MultiPoint' THEN 'POINT'
                WHEN 'ST_LineString' THEN 'LINESTRING' WHEN 'ST_MultiLineString' THEN 'LINESTRING'
                WHEN 'ST_Polygon' THEN 'POLYGON' WHEN 'ST_MultiPolygon' THEN 'POLYGON'
                ELSE 'OTHER' END
            FROM {stagingTable}
            WHERE geometry IS NOT NULL;
            """, transaction.Connection, transaction);
        command.CommandTimeout = 0;
        var families = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            families.Add(reader.GetString(0));
        }

        return families;
    }

    private static string Family(string geometryType) => geometryType.Replace("MULTI", string.Empty, StringComparison.Ordinal);

    private static string Plural(string family) => family switch
    {
        "POINT" => "points",
        "LINESTRING" => "lines",
        "POLYGON" => "polygons",
        _ => "mixed geometry"
    };
}
