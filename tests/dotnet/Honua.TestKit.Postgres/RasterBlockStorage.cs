// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.TestKit;

// Test schemas declare their own raster_data table. The production block-storage migration
// (table, write trigger and NoData restore function) and the fourth-band alpha migration install beside it.
public static class RasterBlockStorage
{
    public const string RasterDataTableDdl = """
        CREATE TABLE IF NOT EXISTS raster_data (
            id BIGSERIAL PRIMARY KEY,
            layer_id INTEGER NOT NULL,
            name VARCHAR(255) NOT NULL,
            description TEXT,
            acquisition_date TIMESTAMPTZ,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at TIMESTAMPTZ,
            width INTEGER,
            height INTEGER,
            band_count INTEGER,
            pixel_type VARCHAR(10),
            srid INTEGER,
            second_band_is_alpha BOOLEAN NOT NULL DEFAULT FALSE,
            upper_left_x DOUBLE PRECISION,
            upper_left_y DOUBLE PRECISION,
            scale_x DOUBLE PRECISION,
            scale_y DOUBLE PRECISION,
            skew_x DOUBLE PRECISION NOT NULL DEFAULT 0,
            skew_y DOUBLE PRECISION NOT NULL DEFAULT 0,
            band_nodata DOUBLE PRECISION[] NOT NULL DEFAULT ARRAY[]::double precision[],
            convex_hull geometry,
            envelope geometry
        );
        """;

    public static string Ddl(string schemaName)
        => ReadMigration(RasterBlockSql.DropPayloadMigrationResourceName, schemaName)
            + ReadMigration(RasterBlockSql.FourthBandAlphaMigrationResourceName, schemaName)
            + ReadMigration(RasterBlockSql.SourceJobKeyMigrationResourceName, schemaName);

    private static string ReadMigration(string resourceName, string schemaName)
    {
        var quotedSchema = SchemaSearchPath.ValidateAndQuote(schemaName);
        using var stream = typeof(RasterBlockSql).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The raster migration {resourceName} was not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("$HonuaSchema$", quotedSchema, StringComparison.Ordinal);
    }

    public static string AssembleRasterSql(string rowAlias = "rd", string? schemaName = null)
    {
        var blocks = QualifyOrSearchPath("raster_blocks", schemaName);
        var restore = QualifyOrSearchPath("restore_block_nodata", schemaName);
        return $"(SELECT {restore}(ST_Union(b.rast), max(b.band_nodata)) FROM {blocks} b WHERE b.raster_data_id = {rowAlias}.id AND b.overview_factor = 1)";
    }

    public static string ReplaceRasterSql(string rasterTransformExpr, string whereClause = "TRUE", string? schemaName = null)
    {
        var table = QualifyOrSearchPath("raster_data", schemaName);
        var writeBlocks = QualifyOrSearchPath("write_raster_blocks", schemaName);
        var assemble = AssembleRasterSql("rd", schemaName);
        return $"""
            WITH updated AS MATERIALIZED (
                SELECT rd.id, ({rasterTransformExpr}) AS rast
                FROM (
                    SELECT rd.*, {assemble} AS raster
                    FROM {table} rd
                    WHERE {whereClause}
                ) rd
            ),
            meta AS MATERIALIZED (
                SELECT id, rast, ST_NumBands(rast) AS band_count,
                       ARRAY(SELECT ST_BandNoDataValue(rast, band) FROM generate_series(1, ST_NumBands(rast)) AS band ORDER BY band) AS band_nodata
                FROM updated
            ),
            headers AS (
                UPDATE {table} rd
                SET width = ST_Width(m.rast), height = ST_Height(m.rast), band_count = m.band_count,
                    pixel_type = CASE WHEN m.band_count > 0 THEN ST_BandPixelType(m.rast, 1) ELSE NULL END,
                    srid = ST_SRID(m.rast), upper_left_x = ST_UpperLeftX(m.rast), upper_left_y = ST_UpperLeftY(m.rast),
                    scale_x = ST_ScaleX(m.rast), scale_y = ST_ScaleY(m.rast), skew_x = ST_SkewX(m.rast), skew_y = ST_SkewY(m.rast),
                    band_nodata = m.band_nodata, convex_hull = ST_ConvexHull(m.rast), envelope = ST_Envelope(m.rast)
                FROM meta m
                WHERE rd.id = m.id
                RETURNING rd.id
            )
            SELECT COUNT(*) FROM (SELECT {writeBlocks}(m.id, m.rast) FROM meta m JOIN headers h ON h.id = m.id) AS written
            """;
    }

    private static string QualifyOrSearchPath(string objectName, string? schemaName)
        => string.IsNullOrWhiteSpace(schemaName)
            ? objectName
            : SchemaSearchPath.QualifyTable(objectName, schemaName);
}
