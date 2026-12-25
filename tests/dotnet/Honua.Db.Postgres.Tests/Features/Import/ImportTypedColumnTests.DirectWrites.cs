// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string OnePolygonNamed = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"poly"}}]}
        """;

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UpsertValuesThatDoNotFitWholeNumberColumn_FailsNamingColumnAndKeepsTable()
    {
        var target = await CreateAppendTargetAsync("direct_fit", "places.geojson", WholeNumberPopulation);
        const string text = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"base-1","pop":"many"}}]}
            """;

        var upserted = await target.LoadAsync(ImportLoadMode.Upsert, "next.geojson", text);

        upserted.Success.Should().BeFalse("a value that does not fit 'pop' must not be stored as empty");
        upserted.ErrorMessage.Should().Contain("'pop'").And.Contain("'many'");
        (await ScalarAsync(target, "SELECT string_agg(pop::text, ',' ORDER BY name) FROM {0}")).Should().Be("1,2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UpsertDecimalsIntoWholeNumberColumn_WidensColumnLikeAppendAndWarnsOnce()
    {
        var target = await CreateAppendTargetAsync("direct_widened", "places.geojson", WholeNumberPopulation);
        const string decimals = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"base-1","pop":1.5}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"added","pop":7}}]}
            """;

        var upserted = await target.LoadAsync(ImportLoadMode.Upsert, "next.geojson", decimals);

        upserted.Success.Should().BeTrue(upserted.ErrorMessage);
        upserted.Warnings.Should().ContainSingle(warning => warning.Contains("'pop'", StringComparison.Ordinal)
            && warning.Contains("decimal", StringComparison.Ordinal));
        (await ScalarAsync(target, "SELECT data_type FROM information_schema.columns WHERE table_schema = '{1}' AND table_name = '{2}' AND column_name = 'pop'"))
            .Should().Be("double precision");
        (await ScalarAsync(target, "SELECT string_agg(name || '=' || pop::text, ',' ORDER BY name) FROM {0}"))
            .Should().Be("added=7,base-1=1.5,base-2=2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendPolygonsIntoPointTableTheImporterDoesNotOwn_RefusesWithGeometryKindsNamed()
    {
        var target = await CreateAppendTargetAsync("direct_kind", "places.geojson", WholeNumberPopulation);
        await ScalarAsync(target, "COMMENT ON TABLE {0} IS NULL");

        var appended = await target.AppendAsync("poly.geojson", OnePolygonNamed);

        appended.Success.Should().BeFalse();
        appended.ErrorMessage.Should().Contain("the file holds polygons, but the dataset holds points")
            .And.NotContain("SQL state");
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendPolygonsIntoPointTypedTableTheImporterDoesNotOwn_RefusesWithGeometryKindsNamed()
    {
        var target = await CreateAppendTargetAsync("direct_typmod", "places.geojson", WholeNumberPopulation);
        await ScalarAsync(target, """
            COMMENT ON TABLE {0} IS NULL;
            ALTER TABLE {0} DROP CONSTRAINT IF EXISTS honua_import_geometry_type;
            ALTER TABLE {0} ALTER COLUMN geometry TYPE geometry(Point, 4326) USING geometry
            """);

        var appended = await target.AppendAsync("poly.geojson", OnePolygonNamed);

        appended.Success.Should().BeFalse();
        appended.ErrorMessage.Should().Contain("the file holds polygons, but the dataset holds points")
            .And.NotContain("SQL state");
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UpsertWithAnInvalidPolygonTheGateSkips_WritesThePointsAndSkipsOnlyThePolygon()
    {
        var target = await CreateAppendTargetAsync(new AppendTargetSource("direct_gate", "places.geojson", WholeNumberPopulation)
        {
            Limits = new ImportLimits { GeometryValidityMode = ValidationMode.Strict, SkipInvalidGeometry = true }
        });
        const string pointAndBowtie = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"base-3","pop":3}},
              {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[2,2],[2,0],[0,2],[0,0]]]},"properties":{"name":"bowtie","pop":"many"}}]}
            """;

        var upserted = await target.LoadAsync(ImportLoadMode.Upsert, "next.geojson", pointAndBowtie);

        upserted.Success.Should().BeTrue(upserted.ErrorMessage);
        upserted.FeatureCount.Should().Be(1, "only the invalid polygon is skipped");
        (await ScalarAsync(target, "SELECT string_agg(name, ',' ORDER BY name) FROM {0}")).Should().Be("base-1,base-2,base-3");
    }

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
        SELECT 1 AS layer_id, 'Published'::text AS layer_name, 'Point'::text AS geometry_type,
               'id'::text AS primary_key_column, 'geom'::text AS geometry_column, NULL::uuid AS source_connection_id, 4326 AS storage_srid, 4326 AS srid,
               '{1}'::text AS table_schema, c.relname::text AS table_name, '{{}}'::jsonb AS storage_options
        FROM pg_catalog.pg_class c
        WHERE c.relnamespace = '"{1}"'::regnamespace AND c.relkind = 'r'
          AND CASE WHEN EXISTS (
                  SELECT 1 FROM pg_catalog.pg_attribute a
                  WHERE a.attrelid = c.oid AND a.attname = 'zone' AND NOT a.attisdropped)
              THEN 1 / (random() * 0)::int = 1 ELSE true END;
        """;
}
