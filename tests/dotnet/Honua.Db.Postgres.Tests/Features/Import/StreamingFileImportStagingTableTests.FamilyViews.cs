// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class StreamingFileImportStagingTableTests
{
    private static readonly string[] _replaceProtectionMigrations =
    [
        "070_AddImportLoadModes.sql",
        "071_FixImportStagingTableNameLength.sql",
        "108_FixLongImportIndexNames.sql",
        "129_ProtectImportTableOwnership.sql",
        "145_ProtectImportDependencies.sql"
    ];

    [IntegrationTest]
    public async Task ImportFileAsync_ReplaceUnderPerTypeView_RecreatesViewOverNewRows()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("family_view_replace");
        try
        {
            await EnsureImportFunctionsAsync();
            foreach (var file in _replaceProtectionMigrations)
            {
                await fixture.ApplyGlobalSeedSqlAsync(await File.ReadAllTextAsync(RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", file)));
            }

            await SeedOverwriteGuardTargetAsync(schema);
            await MarkImporterOwnedAsync(schema, OverwriteGuardPhysicalTable);
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using (var create = new NpgsqlCommand(
                GeometryFamilyViews.CreateSql(
                    schema, OverwriteGuardPhysicalTable, new GeometryFamilyViews.FamilyFilter("Point", "geometry")), connection))
            {
                await create.ExecuteNonQueryAsync();
            }

            var result = await ImportOverwriteGuardFixtureAsync(schema, ImportLoadMode.Replace);

            result.Success.Should().BeTrue(result.ErrorMessage);
            var viewName = GeometryFamilyViews.ViewName(OverwriteGuardPhysicalTable, "Point");
            (await ReadOverwriteGuardRowsAsync(schema, viewName)).Select(row => (row.Name, row.Code, row.Wkt))
                .Should().Equal(OverwriteGuardFixtureRows);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
            await EnsureImportFunctionsAsync();
        }
    }

    [IntegrationTest]
    public async Task PerTypeView_OverGenericColumn_KeepsRowsWithoutGeometry()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("family_view_nulls");
        try
        {
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using (var create = new NpgsqlCommand($"""
                CREATE TABLE "{schema}".shapes (id integer PRIMARY KEY, geom geometry(Geometry, 4326));
                INSERT INTO "{schema}".shapes VALUES
                    (1, ST_SetSRID(ST_Point(1, 1), 4326)),
                    (2, ST_SetSRID(ST_Point(2, 2), 4326)),
                    (3, ST_SetSRID(ST_Point(3, 3), 4326)),
                    (4, NULL),
                    (5, ST_GeomFromText('LINESTRING(0 0, 1 1)', 4326));
                {GeometryFamilyViews.CreateSql(schema, "shapes", new GeometryFamilyViews.FamilyFilter("Point", "geom"))}
                INSERT INTO "{schema}"."{GeometryFamilyViews.ViewName("shapes", "Point")}" VALUES (6, NULL);
                """, connection))
            {
                await create.ExecuteNonQueryAsync();
            }

            await using var count = new NpgsqlCommand(
                $"""SELECT array_agg(id ORDER BY id) FROM "{schema}"."{GeometryFamilyViews.ViewName("shapes", "Point")}" """,
                connection);
            ((int[])(await count.ExecuteScalarAsync())!).Should().Equal(1, 2, 3, 4, 6);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Migration289_UpgradesLegacyPerTypeView_ToRetainRowsWithoutGeometry()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("family_view_migrate");
        try
        {
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            var viewName = GeometryFamilyViews.ViewName("shapes", "Point");
            await CreateLegacyPointViewAsync(connection, schema, viewName);

            (await ReadViewIdsAsync(connection, schema, viewName)).Should().Equal(1);
            var migrationSql = await File.ReadAllTextAsync(
                RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "289_RefreshGeometryFamilyViews.sql"));
            await using (var migrate = new NpgsqlCommand(migrationSql, connection))
            {
                await migrate.ExecuteNonQueryAsync();
                await migrate.ExecuteNonQueryAsync();
            }

            (await ReadViewIdsAsync(connection, schema, viewName)).Should().Equal(1, 2);
            await using var comment = new NpgsqlCommand(
                $"""SELECT obj_description('"{schema}"."{viewName}"'::regclass, 'pg_class')""", connection);
            ((string)(await comment.ExecuteScalarAsync())!).Should().Be($"{GeometryFamilyViews.MarkerPrefix}geom");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task NameTakenByOtherAsync_HandlesUncommentedAndOtherViewsWithoutThreeValuedNullBypass()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("family_view_owner_guard");
        try
        {
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            var ownView = GeometryFamilyViews.ViewName("roads", "Point");
            var uncommentedView = GeometryFamilyViews.ViewName("roads", "LineString");
            var otherCommentView = GeometryFamilyViews.ViewName("roads", "Polygon");
            await SeedOwnerGuardRelationsAsync(connection, schema);

            var scope = new GeometryFamilyViews.TableScope
            {
                Connection = connection,
                Schema = schema,
                Table = "roads"
            };

            (await GeometryFamilyViews.NameTakenByOtherAsync(scope, "missing_view", CancellationToken.None)).Should().BeFalse();
            (await GeometryFamilyViews.NameTakenByOtherAsync(scope, ownView, CancellationToken.None)).Should().BeFalse();
            (await GeometryFamilyViews.NameTakenByOtherAsync(scope, uncommentedView, CancellationToken.None)).Should().BeTrue();
            (await GeometryFamilyViews.NameTakenByOtherAsync(scope, otherCommentView, CancellationToken.None)).Should().BeTrue();
            (await GeometryFamilyViews.NameTakenByOtherAsync(scope, "foreign_marked_view", CancellationToken.None)).Should().BeTrue();
            (await GeometryFamilyViews.NameTakenByOtherAsync(scope, "colliding_table", CancellationToken.None)).Should().BeTrue();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task SeedOwnerGuardRelationsAsync(NpgsqlConnection connection, string schema)
    {
        var uncommentedView = GeometryFamilyViews.ViewName("roads", "LineString");
        var otherCommentView = GeometryFamilyViews.ViewName("roads", "Polygon");
        await using var setup = new NpgsqlCommand($"""
            CREATE TABLE "{schema}".roads (id integer PRIMARY KEY, geom geometry(Geometry, 4326));
            CREATE TABLE "{schema}".other_roads (id integer PRIMARY KEY, geom geometry(Geometry, 4326));
            {GeometryFamilyViews.CreateSql(schema, "roads", new GeometryFamilyViews.FamilyFilter("Point", "geom"))}
            CREATE VIEW "{schema}"."{uncommentedView}" AS
                SELECT * FROM "{schema}".roads;
            CREATE VIEW "{schema}"."{otherCommentView}" AS
                SELECT * FROM "{schema}".roads;
            COMMENT ON VIEW "{schema}"."{otherCommentView}" IS 'customer-owned view';
            CREATE VIEW "{schema}".foreign_marked_view AS
                SELECT * FROM "{schema}".other_roads;
            COMMENT ON VIEW "{schema}".foreign_marked_view IS '{GeometryFamilyViews.MarkerPrefix}geom';
            CREATE TABLE "{schema}".colliding_table (id integer PRIMARY KEY);
            """, connection);
        await setup.ExecuteNonQueryAsync();
    }

    private static async Task CreateLegacyPointViewAsync(NpgsqlConnection connection, string schema, string viewName)
    {
        await using var setup = new NpgsqlCommand($"""
            CREATE TABLE "{schema}".shapes (id integer PRIMARY KEY, geom geometry(Geometry, 4326));
            INSERT INTO "{schema}".shapes VALUES
                (1, ST_SetSRID(ST_Point(1, 1), 4326)),
                (2, NULL),
                (3, ST_GeomFromText('LINESTRING(0 0, 1 1)', 4326));
            CREATE VIEW "{schema}"."{viewName}" AS
            SELECT * FROM "{schema}".shapes
            WHERE GeometryType(geom) IN ({GeometryFamilyViews.TypeList("Point")})
            WITH LOCAL CHECK OPTION;
            COMMENT ON VIEW "{schema}"."{viewName}" IS '{GeometryFamilyViews.MarkerPrefix}geom';
            """, connection);
        await setup.ExecuteNonQueryAsync();
    }

    private static async Task<int[]> ReadViewIdsAsync(NpgsqlConnection connection, string schema, string viewName)
    {
        await using var command = new NpgsqlCommand(
            $"""SELECT array_agg(id ORDER BY id) FROM "{schema}"."{viewName}" """, connection);
        return (int[])(await command.ExecuteScalarAsync())!;
    }
}
