// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

// What the new rows of a table copied from a remote source must keep for the layers already published from it. Read from the staging table, so a refusal leaves the earlier rows in place.
internal static class ImportReplacementContract
{
    private const string GeometryColumn = "geom";

    internal sealed record Replacement(PublishedImportLayers.Table Live, string StagingTable, int Srid);

    internal static async Task<IReadOnlyList<string>> DescribeProblemsAsync(
        NpgsqlTransaction transaction, Replacement replacement, CancellationToken cancellationToken)
    {
        var layers = await PublishedImportLayers.ReadAsync(transaction, replacement.Live, cancellationToken).ConfigureAwait(false);
        if (layers.Count == 0)
        {
            return [];
        }

        var stagedType = await ReadGeometryTypeAsync(transaction, replacement.Live.Schema, replacement.StagingTable).ConfigureAwait(false);
        var staged = new ImportPublishedGeometryGuard.StagedGeometry(replacement.Live, replacement.StagingTable) { GeometryColumn = GeometryColumn };
        List<string> problems =
        [
            .. await DescribeGeometryChangesAsync(transaction, (staged, stagedType, layers), cancellationToken).ConfigureAwait(false),
            .. await DescribeLostGeometryAsync(transaction, (replacement, layers), cancellationToken).ConfigureAwait(false),
            .. stagedType is null ? [] : DescribeOtherSrids(layers, replacement.Srid),
            .. await ReplaceImportPublishedFieldGuard.DescribeBrokenFieldsAsync(transaction, staged, cancellationToken).ConfigureAwait(false)
        ];
        if (problems.Count > 0)
        {
            return problems;
        }

        try
        {
            await PostgreSqlLayerPublishingService.RequireServableByLayersOfAsync(
                new(transaction, replacement.Live.Schema, replacement.StagingTable)
                {
                    GeometryColumn = stagedType is null ? null : GeometryColumn
                },
                replacement.Live,
                cancellationToken).ConfigureAwait(false);
            return [];
        }
        catch (LayerPublishingException ex)
        {
            return [ex.Message];
        }
    }

    // Publishing a table again rewrites the fields of its layers, but not the geometry column they read or the
    // coordinate system they read it in.
    internal static async Task<IReadOnlyList<string>> DescribeProblemsOfRepublishedLayersAsync(
        NpgsqlTransaction transaction, Replacement replacement, CancellationToken cancellationToken)
    {
        var layers = await PublishedImportLayers.ReadAsync(transaction, replacement.Live, cancellationToken).ConfigureAwait(false);
        var stagedType = await ReadGeometryTypeAsync(transaction, replacement.Live.Schema, replacement.StagingTable).ConfigureAwait(false);
        var lostGeometry = await DescribeLostGeometryAsync(transaction, (replacement, layers), cancellationToken).ConfigureAwait(false);
        return stagedType is null ? lostGeometry : [.. lostGeometry, .. DescribeOtherSrids(layers, replacement.Srid)];
    }

    // A layer keeps reading the geometry column it was published with, also when its table is published again.
    private static async Task<List<string>> DescribeLostGeometryAsync(
        NpgsqlTransaction transaction,
        (Replacement Rows, List<PublishedImportLayers.Layer> Layers) replacement,
        CancellationToken cancellationToken)
    {
        var (rows, layers) = replacement;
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

    private static IEnumerable<string> DescribeOtherSrids(List<PublishedImportLayers.Layer> layers, int srid)
        => layers.Where(layer => layer.Srid != srid).Select(layer => string.Create(
            CultureInfo.InvariantCulture,
            $"layer '{layer.Name}': coordinate system changes from EPSG:{layer.Srid} to EPSG:{srid}"));

    private static async Task<IReadOnlyList<string>> DescribeGeometryChangesAsync(
        NpgsqlTransaction transaction,
        (ImportPublishedGeometryGuard.StagedGeometry Rows, string? Type, List<PublishedImportLayers.Layer> Layers) staged,
        CancellationToken cancellationToken)
    {
        var (rows, stagedType, layers) = staged;
        var liveType = await ReadGeometryTypeAsync(transaction, rows.Live.Schema, rows.Live.Name).ConfigureAwait(false);
        if (liveType is not null && liveType != stagedType && (stagedType is null || liveType != "GEOMETRY"))
        {
            return [$"the geometry changes from {liveType} to {stagedType ?? "none"}"];
        }

        var typedLayers = layers.Where(ServesOneGeometryType).ToArray();
        if (stagedType is null || typedLayers.Length == 0)
        {
            return [];
        }

        IReadOnlyList<string> families = ImportPublishedGeometryGuard.DeclaresOneKind(stagedType)
            ? [ImportPublishedGeometryGuard.Family(stagedType)]
            : await ImportPublishedGeometryGuard.ReadStagedFamiliesAsync(transaction, rows, cancellationToken).ConfigureAwait(false);
        return [.. typedLayers.SelectMany(layer => DescribeForeignRows(layer, families))];
    }

    // A layer over a geometry-family view reads only the rows of its own type.
    private static bool ServesOneGeometryType(PublishedImportLayers.Layer layer)
        => layer.Binding == PublishedImportLayers.Binding.Table
           && layer.GeometryType is { } type
           && ImportPublishedGeometryGuard.DeclaresOneKind(type.ToUpperInvariant());

    private static IEnumerable<string> DescribeForeignRows(PublishedImportLayers.Layer layer, IReadOnlyList<string> families)
    {
        var served = ImportPublishedGeometryGuard.Family(layer.GeometryType!.ToUpperInvariant());
        var foreign = families.Where(family => family != served).Select(ImportPublishedGeometryGuard.Plural).ToArray();
        return foreign.Length == 0
            ? []
            : [$"layer '{layer.Name}' serves {ImportPublishedGeometryGuard.Plural(served)}, but the new rows hold {string.Join(" and ", foreign)}"];
    }

    private static async Task<string?> ReadGeometryTypeAsync(NpgsqlTransaction transaction, string schema, string table)
    {
        await using var command = new NpgsqlCommand("""
            SELECT replace(upper(type), 'MULTI', '') FROM geometry_columns
            WHERE f_table_schema = @schema AND f_table_name = @table AND f_geometry_column = @geometry
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("geometry", GeometryColumn);
        return await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) as string;
    }
}
