// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// Staged rows are checked against the dataset's geometry contract before they reach the live table.
// A dataset keeps its geometry kind across append and replace; a replace under published layers also
// keeps their coordinate system and every field they serve, because the layers would otherwise describe
// the new rows with the old contract. Any such change is refused with the difference and the layers
// named; nothing is written.
internal static class ImportPublishedGeometryGuard
{
    internal sealed record StagedGeometry(PublishedImportLayers.Table Live, string StagingTable)
    {
        internal string? LiveGeometryType { get; init; }

        internal int? ReplacementSrid { get; init; }
    }

    public static async Task ThrowIfContractChangesAsync(
        NpgsqlTransaction transaction,
        StagedGeometry staged,
        CancellationToken cancellationToken)
    {
        var layers = await PublishedImportLayers.ReadAsync(transaction, staged.Live, cancellationToken).ConfigureAwait(false);
        var problems = new List<string>();
        if (staged.LiveGeometryType is { } liveType)
        {
            var stagedFamilies = await ReadStagedFamiliesAsync(transaction, staged, cancellationToken).ConfigureAwait(false);
            var foreign = stagedFamilies.Where(family => family != Family(liveType)).ToArray();
            if (foreign.Length > 0)
            {
                problems.Add($"the file holds {string.Join(" and ", foreign.Select(Plural))}, but the dataset holds {Plural(Family(liveType))}{Published(layers)}");
            }
        }

        if (staged.ReplacementSrid is { } srid && layers.Count > 0)
        {
            problems.AddRange(layers
                .Where(layer => layer.Srid != srid)
                .Select(layer => string.Create(CultureInfo.InvariantCulture,
                    $"layer '{layer.Name}': coordinate system changes from EPSG:{layer.Srid} to EPSG:{srid}")));
            problems.AddRange(await ReplaceImportPublishedFieldGuard.DescribeBrokenFieldsAsync(transaction, staged, cancellationToken)
                .ConfigureAwait(false));
        }

        if (problems.Count > 0)
        {
            throw new InvalidDataException(
                $"The {(staged.ReplacementSrid is null ? "appended" : "replacement")} file does not match the dataset, so the existing table was kept. "
                + string.Join("; ", problems)
                + ". Import a file with the same geometry kind, target coordinate system and published fields, or import it as a new dataset.");
        }
    }

    private static string Published(List<PublishedImportLayers.Layer> layers)
        => layers.Count == 0
            ? string.Empty
            : $" (published as {string.Join(", ", layers.Select(layer => $"'{layer.Name}'"))})";

    private static async Task<List<string>> ReadStagedFamiliesAsync(
        NpgsqlTransaction transaction, StagedGeometry staged, CancellationToken cancellationToken)
    {
        var stagingTable = $"{SqlIdentifier.QuoteIdentifier(staged.Live.Schema)}.{SqlIdentifier.QuoteIdentifier(staged.StagingTable)}";
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT CASE ST_GeometryType(geometry)
                WHEN 'ST_Point' THEN 'POINT' WHEN 'ST_MultiPoint' THEN 'POINT'
                WHEN 'ST_LineString' THEN 'LINESTRING' WHEN 'ST_MultiLineString' THEN 'LINESTRING'
                WHEN 'ST_Polygon' THEN 'POLYGON' WHEN 'ST_MultiPolygon' THEN 'POLYGON'
                WHEN 'ST_GeometryCollection' THEN 'GEOMETRYCOLLECTION'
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
        "GEOMETRYCOLLECTION" => "geometry collections",
        _ => "mixed geometry"
    };
}
