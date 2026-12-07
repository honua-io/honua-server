// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using DbUp.Engine.Transactions;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

// Pre-seeded post-260 databases already hold raster_data without the dropped monolithic raster
// column before DbUp journals historical migrations. Strip only the legacy raster_data.raster DDL
// from frozen pre-260 scripts so first-run adoption and schema provisioning complete cleanly
// before 260_DropRasterDataPayload.sql ensures headers, indexes, and raster_blocks.
internal sealed class PostDropRasterPayloadScriptProvider(IScriptProvider source) : IScriptProvider
{
    private const string ExternalStorageMigration = "Honua.Server.Migrations.055_SetRasterDataExternalStorage.sql";

    private static readonly string[] _rasterColumnStatements =
    [
        "ALTER TABLE $HonuaSchema$.raster_data ALTER COLUMN raster SET STORAGE EXTERNAL;",
        "CREATE INDEX IF NOT EXISTS idx_raster_data_raster_gist ON $HonuaSchema$.raster_data USING GIST (ST_ConvexHull(raster));",
        "CREATE INDEX IF NOT EXISTS idx_raster_data_envelope ON $HonuaSchema$.raster_data USING GIST (ST_Envelope(raster));",
        "COMMENT ON COLUMN $HonuaSchema$.raster_data.raster IS 'PostGIS raster data with all bands and metadata';",
    ];

    public IEnumerable<SqlScript> GetScripts(IConnectionManager connectionManager)
        => source.GetScripts(connectionManager).Select(Render);

    internal static SqlScript Render(SqlScript script)
    {
        if (script.Name == PostgresCoreSchemaGuard.RasterTablesMigration)
        {
            return RenderRasterTablesMigration(script);
        }

        if (script.Name == RasterBlockSql.MigrationResourceName)
        {
            return new SqlScript(
                script.Name,
                "-- raster_data.raster already dropped; raster_blocks provisioned by 260_DropRasterDataPayload.sql\n",
                script.SqlScriptOptions);
        }

        if (script.Name == ExternalStorageMigration)
        {
            var contents = script.Contents.Replace(
                "EXECUTE 'ALTER TABLE $HonuaSchema$.raster_data ALTER COLUMN raster SET STORAGE EXTERNAL';",
                "NULL;",
                StringComparison.Ordinal);
            return new SqlScript(script.Name, contents, script.SqlScriptOptions);
        }

        return script;
    }

    private static SqlScript RenderRasterTablesMigration(SqlScript script)
    {
        var contents = script.Contents;
        foreach (var statement in _rasterColumnStatements)
        {
            contents = contents.Replace(statement, string.Empty, StringComparison.Ordinal);
        }

        // Stripping legacy raster-column DDL changes the frozen script's hash. Carry its
        // existing review into the rendered script only after validating the original bytes.
        if (MigrationSafetyClassifier.Classify(script.Name, script.Contents).Classification ==
            MigrationSafetyClassification.ContractAnnotated)
        {
            contents += "\n-- honua:compatibility-review reason=Preserve reviewed raster migration on post-260 seeded schema\n";
        }

        return new SqlScript(script.Name, contents, script.SqlScriptOptions);
    }
}
