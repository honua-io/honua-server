// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DbUp.Engine;
using DbUp.Engine.Transactions;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

// Pre-seeded post-260 databases already hold raster_data without the dropped monolithic raster
// column before DbUp journals historical migrations. Strip only the legacy raster_data.raster lines
// from frozen pre-260 scripts so first-run adoption and schema provisioning complete cleanly
// before 260_DropRasterDataPayload.sql ensures headers, indexes, and raster_blocks.
internal sealed class PostDropRasterPayloadScriptProvider(IScriptProvider source) : IScriptProvider
{
    private const string ExternalStorageMigration = "Honua.Server.Migrations.055_SetRasterDataExternalStorage.sql";
    private const string RasterColumnStorageMarker = "raster_data ALTER COLUMN raster SET STORAGE EXTERNAL";

    private static readonly string[] _omittedRasterTableMarkers =
    [
        RasterColumnStorageMarker,
        "idx_raster_data_raster_gist",
        "idx_raster_data_envelope ON",
        "raster_data.raster IS",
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
            var lines = script.Contents.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(RasterColumnStorageMarker, StringComparison.Ordinal))
                {
                    lines[i] = "        NULL;";
                }
            }

            return new SqlScript(script.Name, string.Join('\n', lines), script.SqlScriptOptions);
        }

        return script;
    }

    private static SqlScript RenderRasterTablesMigration(SqlScript script)
    {
        var keptLines = script.Contents
            .Split('\n')
            .Where(line => !MatchesOmittedRasterLine(line));
        var contents = string.Join('\n', keptLines);

        // Stripping legacy raster-column lines changes the frozen script's hash. Carry its
        // existing review into the rendered script only after validating the original bytes.
        if (MigrationSafetyClassifier.Classify(script.Name, script.Contents).Classification ==
            MigrationSafetyClassification.ContractAnnotated)
        {
            contents += "\n-- honua:compatibility-review reason=Preserve reviewed raster migration on post-260 seeded schema\n";
        }

        return new SqlScript(script.Name, contents, script.SqlScriptOptions);
    }

    private static bool MatchesOmittedRasterLine(string line)
        => _omittedRasterTableMarkers.Any(marker => line.Contains(marker, StringComparison.Ordinal));
}
