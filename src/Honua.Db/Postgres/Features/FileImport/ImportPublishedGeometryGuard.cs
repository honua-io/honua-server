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
// named; nothing is written. Direct writes are held to the kind and coordinate system the live table declares.
internal static class ImportPublishedGeometryGuard
{
    internal sealed record StagedGeometry(PublishedImportLayers.Table Live, string StagingTable)
    {
        internal string? LiveGeometryType { get; init; }

        internal int? ReplacementSrid { get; init; }

        internal string GeometryColumn { get; init; } = "geometry";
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
            problems.AddRange(GeometryKindProblem(stagedFamilies, liveType, layers));
        }

        if (staged.ReplacementSrid is { } srid && layers.Count > 0)
        {
            problems.AddRange(layers
                .Where(layer => layer.Srid != srid)
                .Select(layer => string.Create(CultureInfo.InvariantCulture,
                    $"layer '{layer.Name}': coordinate system changes from EPSG:{layer.Srid} to EPSG:{srid}")));
            problems.AddRange(await DescribeLostGeometryAsync(transaction, (staged, layers), cancellationToken).ConfigureAwait(false));
            problems.AddRange(await ReplaceImportPublishedFieldGuard.DescribeBrokenFieldsAsync(transaction, staged, cancellationToken)
                .ConfigureAwait(false));
        }

        ThrowIfAny(problems, staged.ReplacementSrid is null ? "appended" : "replacement");
    }

    // A direct write checks each batch against the geometry kind and coordinate system the live
    // table declares, through a column type or an import constraint, before writing it.
    public static async Task ThrowIfDirectWriteDoesNotFitAsync(
        NpgsqlTransaction transaction,
        DirectWrite write,
        CancellationToken cancellationToken)
    {
        if (await ReadDeclaredGeometryAsync(transaction, write.Live, cancellationToken).ConfigureAwait(false) is not { } declared)
        {
            return;
        }

        var problems = new List<string>();
        if (DeclaresOneKind(declared.Type) && write.Families.Any(family => family != Family(declared.Type)))
        {
            var layers = await PublishedImportLayers.ReadAsync(transaction, write.Live, cancellationToken).ConfigureAwait(false);
            problems.AddRange(GeometryKindProblem(write.Families, declared.Type, layers));
        }

        if (declared.Srid != 0 && declared.Srid != write.Srid)
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"the file is stored in EPSG:{write.Srid}, but the dataset holds EPSG:{declared.Srid}"));
        }

        ThrowIfAny(problems, "imported");
    }

    internal sealed record DirectWrite(PublishedImportLayers.Table Live, IReadOnlyList<string> Families, int Srid);

    private sealed record DeclaredGeometry(string Type, int Srid);

    private static void ThrowIfAny(List<string> problems, string fileRole)
    {
        if (problems.Count > 0)
        {
            throw new InvalidDataException(
                $"The {fileRole} file does not match the dataset, so the existing table was kept. "
                + string.Join("; ", problems)
                + ". Import a file with the same geometry kind, target coordinate system and published fields, or import it as a new dataset.");
        }
    }

    private static IEnumerable<string> GeometryKindProblem(
        IReadOnlyCollection<string> fileFamilies, string liveType, List<PublishedImportLayers.Layer> layers)
    {
        var foreign = fileFamilies.Distinct().Where(family => family != Family(liveType)).ToArray();
        return foreign.Length == 0
            ? []
            : [$"the file holds {string.Join(" and ", foreign.Select(Plural))}, but the dataset holds {Plural(Family(liveType))}{Published(layers)}"];
    }

    internal static bool DeclaresOneKind(string type) => Family(type) is "POINT" or "LINESTRING" or "POLYGON";

    private static async Task<DeclaredGeometry?> ReadDeclaredGeometryAsync(
        NpgsqlTransaction transaction, PublishedImportLayers.Table live, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT upper(type), srid FROM geometry_columns
            WHERE f_table_schema = @schema AND f_table_name = @table AND f_geometry_column = 'geometry'
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("@schema", live.Schema);
        command.Parameters.AddWithValue("@table", live.Name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new DeclaredGeometry(reader.GetString(0), reader.GetInt32(1))
            : null;
    }

    // A layer keeps reading the geometry column it was published with, also when its table is published again.
    internal static async Task<List<string>> DescribeLostGeometryAsync(
        NpgsqlTransaction transaction,
        (StagedGeometry Rows, List<PublishedImportLayers.Layer> Layers) staged,
        CancellationToken cancellationToken)
    {
        var (rows, layers) = staged;
        await using var command = new NpgsqlCommand("""
            SELECT live.attname::text
            FROM pg_catalog.pg_attribute live
            WHERE live.attrelid = to_regclass(@live)
              AND live.attname::text = ANY(@columns)
              AND live.attnum > 0
              AND NOT live.attisdropped
              AND NOT EXISTS (
                  SELECT 1
                  FROM pg_catalog.pg_attribute staged
                  INNER JOIN pg_catalog.pg_type kind ON kind.oid = staged.atttypid
                  WHERE staged.attrelid = to_regclass(@staged)
                    AND staged.attname = live.attname
                    AND kind.typname IN ('geometry', 'geography')
                    AND NOT staged.attisdropped)
            """, transaction.Connection, transaction);
        var schema = SqlIdentifier.QuoteIdentifier(rows.Live.Schema);
        command.Parameters.AddWithValue("live", $"{schema}.{SqlIdentifier.QuoteIdentifier(rows.Live.Name)}");
        command.Parameters.AddWithValue("staged", $"{schema}.{SqlIdentifier.QuoteIdentifier(rows.StagingTable)}");
        command.Parameters.AddWithValue("columns", layers.Select(layer => layer.GeometryColumn).OfType<string>().ToArray());
        var lost = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            lost.Add(reader.GetString(0));
        }

        return [.. layers.Where(layer => layer.GeometryColumn is { } column && lost.Contains(column)).Select(layer =>
            $"layer '{layer.Name}' reads its geometry from column '{layer.GeometryColumn}', which the new rows do not have")];
    }

    private static string Published(List<PublishedImportLayers.Layer> layers)
        => layers.Count == 0
            ? string.Empty
            : $" (published as {string.Join(", ", layers.Select(layer => $"'{layer.Name}'"))})";

    internal static async Task<List<string>> ReadStagedFamiliesAsync(
        NpgsqlTransaction transaction, StagedGeometry staged, CancellationToken cancellationToken)
    {
        var stagingTable = $"{SqlIdentifier.QuoteIdentifier(staged.Live.Schema)}.{SqlIdentifier.QuoteIdentifier(staged.StagingTable)}";
        var geometry = SqlIdentifier.QuoteIdentifier(staged.GeometryColumn);
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT CASE ST_GeometryType({geometry})
                WHEN 'ST_Point' THEN 'POINT' WHEN 'ST_MultiPoint' THEN 'POINT'
                WHEN 'ST_LineString' THEN 'LINESTRING' WHEN 'ST_MultiLineString' THEN 'LINESTRING'
                WHEN 'ST_Polygon' THEN 'POLYGON' WHEN 'ST_MultiPolygon' THEN 'POLYGON'
                WHEN 'ST_GeometryCollection' THEN 'GEOMETRYCOLLECTION'
                ELSE 'OTHER' END
            FROM {stagingTable}
            WHERE {geometry} IS NOT NULL;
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

    internal static string Family(string geometryType)
        => geometryType.Replace("MULTI", string.Empty, StringComparison.Ordinal).TrimEnd('M');

    internal static string Plural(string family) => family switch
    {
        "POINT" => "points",
        "LINESTRING" => "lines",
        "POLYGON" => "polygons",
        "GEOMETRYCOLLECTION" => "geometry collections",
        _ => "mixed geometry"
    };
}
