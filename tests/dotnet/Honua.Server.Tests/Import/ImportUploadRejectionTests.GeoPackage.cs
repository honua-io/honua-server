// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Data.Sqlite;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportUploadRejectionTests
{
    private const int SqlitePageSize = 4096;

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_SqliteDatabaseWithoutGeoPackageTables_SaysItIsNotACompleteGeoPackage()
    {
        using var upload = Upload("plain.gpkg", await SqliteDatabaseAsync("parcels"));
        using var response = await PostAsync(new WebAppFixture(), upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().Contain("not a complete GeoPackage").And.Contain("gpkg_contents");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_GeoPackageWithDamagedPages_SaysTheGeoPackageIsDamaged()
    {
        using var upload = Upload("damaged.gpkg", await DamagedGeoPackageAsync());
        using var response = await PostAsync(new WebAppFixture(), upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().Contain("GeoPackage is damaged or incomplete");
    }

    // The header and schema page stay readable; every later page is overwritten, so the failure
    // surfaces only when gpkg_contents rows are read.
    private static async Task<byte[]> DamagedGeoPackageAsync()
    {
        var bytes = await SqliteDatabaseAsync("gpkg_contents", "gpkg_geometry_columns");
        bytes.AsSpan(SqlitePageSize).Fill(0xFF);
        return bytes;
    }

    // Rows go into the first table, so its pages follow the schema page; the others stay empty.
    private static async Task<byte[]> SqliteDatabaseAsync(params string[] tableNames)
    {
        var path = Path.Join(Path.GetTempPath(), $"import-{Guid.NewGuid():N}.sqlite");
        try
        {
            var builder = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
            await using (var connection = new SqliteConnection(builder.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"""
                    PRAGMA page_size = {SqlitePageSize};
                    {string.Concat(tableNames.Select(name => $"CREATE TABLE {name} (table_name TEXT, data_type TEXT, srs_id INTEGER);"))}
                    WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 200)
                    INSERT INTO {tableNames[0]} SELECT printf('layer_%04d_%s', i, hex(randomblob(32))), 'features', 4326 FROM n;
                    """);
                await command.ExecuteNonQueryAsync();
            }

            return await File.ReadAllBytesAsync(path);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
