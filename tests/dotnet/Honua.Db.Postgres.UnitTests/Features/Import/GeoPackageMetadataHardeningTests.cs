// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed class GeoPackageMetadataHardeningTests
{
    [UnitTest]
    public async Task ReadGeoPackage_NullColumnName_ThrowsInvalidDataException()
    {
        await WithGeoPackageAsync(
            """
            DROP TABLE gpkg_geometry_columns;
            CREATE TABLE gpkg_geometry_columns (table_name TEXT, column_name TEXT, srs_id INTEGER);
            INSERT INTO gpkg_geometry_columns VALUES ('sample_layer', NULL, 4326);
            """,
            async filePath =>
            {
                Func<Task> action = async () => await ReadAllFeaturesAsync(filePath);
                await action.Should().ThrowAsync<InvalidDataException>()
                    .WithMessage("*column_name*");
            });
    }

    [UnitTest]
    public async Task ReadGeoPackage_NullTableName_ThrowsInvalidDataException()
    {
        await WithGeoPackageAsync(
            """
            DROP TABLE gpkg_contents;
            CREATE TABLE gpkg_contents (table_name TEXT, data_type TEXT);
            INSERT INTO gpkg_contents VALUES (NULL, 'features');
            """,
            async filePath =>
            {
                Func<Task> action = async () => await ReadAllFeaturesAsync(filePath);
                await action.Should().ThrowAsync<InvalidDataException>()
                    .WithMessage("*does not contain any feature layers*");
            });
    }

    [UnitTest]
    public async Task ReadGeoPackage_MissingGeometryColumnInFeatureTable_ThrowsInvalidDataException()
    {
        await WithGeoPackageAsync(
            "UPDATE gpkg_geometry_columns SET column_name = 'missing_geom' WHERE table_name = 'sample_layer';",
            async filePath =>
            {
                Func<Task> action = async () => await ReadAllFeaturesAsync(filePath);
                await action.Should().ThrowAsync<InvalidDataException>()
                    .WithMessage("*geometry column*");
            });
    }

    [UnitTest]
    public async Task PreviewGeoPackage_SrsIdOutsideInt32WithoutSpatialRefSys_ReturnsNullSrid()
    {
        await WithGeoPackageAsync(
            """
            DROP TABLE gpkg_spatial_ref_sys;
            UPDATE gpkg_geometry_columns SET srs_id = 3000000000 WHERE table_name = 'sample_layer';
            """,
            async filePath =>
            {
                await using var stream = File.OpenRead(filePath);
                var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(stream, "large-srs.gpkg");
                preview.DetectedSrid.Should().BeNull();
            });
    }

    [UnitTest]
    public async Task PreviewGeoPackage_SrsIdOutsideInt32WithEpsgSpatialRefSys_ResolvesOrganizationCoordSysId()
    {
        await WithGeoPackageAsync(
            """
            INSERT INTO gpkg_spatial_ref_sys (srs_name, srs_id, organization, organization_coordsys_id, definition)
            VALUES ('WGS 84 large id', 3000000000, 'EPSG', 4326, 'GEOGCS[]');
            UPDATE gpkg_geometry_columns SET srs_id = 3000000000 WHERE table_name = 'sample_layer';
            """,
            async filePath =>
            {
                await using var stream = File.OpenRead(filePath);
                var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(stream, "large-srs-epsg.gpkg");
                preview.DetectedSrid.Should().Be(4326);
            });
    }

    [UnitTest]
    public async Task PreviewGeoPackage_OrganizationCoordSysIdOutsideInt32_ReturnsNullSrid()
    {
        await WithGeoPackageAsync(
            """
            UPDATE gpkg_spatial_ref_sys SET organization_coordsys_id = 3000000000 WHERE srs_id = 4326;
            """,
            async filePath =>
            {
                await using var stream = File.OpenRead(filePath);
                var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(stream, "large-org-id.gpkg");
                preview.DetectedSrid.Should().BeNull();
            });
    }

    private static async Task WithGeoPackageAsync(string sql, Func<string, Task> test)
    {
        var filePath = Path.Join(Path.GetTempPath(), $"honua-gpkg-meta-{Guid.NewGuid():N}.gpkg");
        try
        {
            GeoPackageTestFiles.Create(filePath);
            await ExecuteSqlAsync(filePath, sql);
            await test(filePath);
        }
        finally
        {
            await GeoPackageTestFiles.DeleteAsync(filePath);
        }
    }

    private static async Task ExecuteSqlAsync(string filePath, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<IFeature>> ReadAllFeaturesAsync(string filePath)
    {
        var features = new List<IFeature>();
        await foreach (var feature in ReadFeatures(filePath))
        {
            features.Add(feature);
        }

        return features;
    }

    private static IAsyncEnumerable<IFeature> ReadFeatures(string filePath)
    {
        var method = typeof(StreamingFileImportService).GetMethod(
            "ReadGeoPackageStreamingAsync",
            BindingFlags.NonPublic | BindingFlags.Static,
            null,
            [typeof(string), typeof(string), typeof(CancellationToken)],
            null)!;
        return (IAsyncEnumerable<IFeature>)method.Invoke(null, [filePath, null, CancellationToken.None])!;
    }
}
