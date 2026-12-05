// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.TestKit;

// Test schemas declare their own raster_data table. The production block-storage migration
// (table, write trigger and NoData restore function) installs beside it.
public static class RasterBlockStorage
{
    public const string RasterDataTableDdl = """
        CREATE TABLE IF NOT EXISTS raster_data (
            id BIGSERIAL PRIMARY KEY,
            layer_id INTEGER NOT NULL,
            name VARCHAR(255) NOT NULL,
            raster raster NOT NULL,
            acquisition_date TIMESTAMPTZ,
            created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            updated_at TIMESTAMPTZ,
            width INTEGER GENERATED ALWAYS AS (ST_Width(raster)) STORED,
            height INTEGER GENERATED ALWAYS AS (ST_Height(raster)) STORED,
            band_count INTEGER GENERATED ALWAYS AS (ST_NumBands(raster)) STORED,
            pixel_type VARCHAR(10) GENERATED ALWAYS AS (ST_BandPixelType(raster, 1)) STORED,
            srid INTEGER GENERATED ALWAYS AS (ST_SRID(raster)) STORED
        );
        """;

    public static string Ddl(string schemaName)
    {
        var quotedSchema = SchemaSearchPath.ValidateAndQuote(schemaName);
        using var stream = typeof(RasterBlockSql).Assembly.GetManifestResourceStream(RasterBlockSql.MigrationResourceName)
            ?? throw new InvalidOperationException($"The raster migration {RasterBlockSql.MigrationResourceName} was not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("$HonuaSchema$", quotedSchema, StringComparison.Ordinal);
    }
}
