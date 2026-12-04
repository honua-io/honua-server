// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_MarkingAnAppendedColumnFails_RollsBackTheColumnItWouldMark()
    {
        var target = await CreateAppendTargetAsync(new AppendTargetSource("marking_atomic", "places.geojson", WholeNumberPopulation)
        {
            MetadataCatalogSql = PublishedLayerCatalogFailingOnceZoneExists
        });
        const string withZone = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"zoned","pop":3,"zone":"R-5"}}]}
            """;

        await target.AppendAsync("zoned.geojson", withZone);

        (await ScalarAsync(target, "SELECT count(*)::text FROM information_schema.columns WHERE table_schema = '{1}' AND table_name = '{2}' AND column_name = 'zone'"))
            .Should().Be("0", "the column and its mark are written together, so a failed mark leaves no unmarked column behind");
    }

    // Every table in the data schema {1} is published; reading the catalog in {0} fails once a table
    // has a 'zone' column. random() keeps the division from being folded at plan time.
    private const string PublishedLayerCatalogFailingOnceZoneExists = """
        CREATE TABLE "{0}".imported_dataset_spatial_metadata (LIKE honua.imported_dataset_spatial_metadata INCLUDING ALL);
        CREATE VIEW "{0}".layers AS
        SELECT 'Published'::text AS layer_name, 4326 AS storage_srid, 4326 AS srid,
               '{1}'::text AS table_schema, c.relname::text AS table_name, '{{}}'::jsonb AS storage_options
        FROM pg_catalog.pg_class c
        WHERE c.relnamespace = '"{1}"'::regnamespace AND c.relkind = 'r'
          AND CASE WHEN EXISTS (
                  SELECT 1 FROM pg_catalog.pg_attribute a
                  WHERE a.attrelid = c.oid AND a.attname = 'zone' AND NOT a.attisdropped)
              THEN 1 / (random() * 0)::int = 1 ELSE true END;
        """;
}
