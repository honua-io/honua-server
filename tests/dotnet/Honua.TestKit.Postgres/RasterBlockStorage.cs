// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.TestKit;

// Test schemas declare their own raster_data table. The production block-storage migration
// (table, write trigger and NoData restore function) installs beside it.
public static class RasterBlockStorage
{
    public static string Ddl(string schemaName)
    {
        var quotedSchema = SchemaSearchPath.ValidateAndQuote(schemaName);
        using var stream = typeof(RasterBlockSql).Assembly.GetManifestResourceStream(RasterBlockSql.MigrationResourceName)
            ?? throw new InvalidOperationException($"The raster migration {RasterBlockSql.MigrationResourceName} was not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("$HonuaSchema$", quotedSchema, StringComparison.Ordinal);
    }
}
