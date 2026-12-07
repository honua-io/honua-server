// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Data.Sqlite;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoPackageCommonSqliteSpellings_AreRead()
    {
        var imported = await ImportGeoPackageAsync("gpkg_spellings", """
            ALTER TABLE sample_layer ADD COLUMN open BOOLEAN;
            ALTER TABLE sample_layer ADD COLUMN d DATE;
            ALTER TABLE sample_layer ADD COLUMN ts DATETIME;
            UPDATE sample_layer SET open = 'true', d = '', ts = '2024-05-31 14:30:00';
            """);

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT properties->>'open', properties->>'d', (properties->>'ts')::timestamptz = '2024-05-31T14:30:00Z'
            FROM "{imported.Schema}"."{imported.Table}"
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("true");
        reader.IsDBNull(1).Should().BeTrue();
        reader.GetBoolean(2).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GeoPackageBadCellAndBadGeometry_FailOnlyTheirRows()
    {
        var imported = await ImportGeoPackageAsync("gpkg_bad_cells", """
            ALTER TABLE sample_layer ADD COLUMN open BOOLEAN;
            UPDATE sample_layer SET open = 1;
            INSERT INTO sample_layer (geom, name, open) SELECT geom, 'bad cell', 'maybe' FROM sample_layer WHERE id = 1;
            INSERT INTO sample_layer (geom, name, open) VALUES (X'0102', 'bad blob', 0);
            """);

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(1);
        var issues = imported.Result.ValidationErrors
            .Where(issue => issue.Code == ImportValidationErrorCodes.SourceFeatureUnreadable).ToList();
        issues.Select(issue => issue.FeatureIndex).Should().Equal(1, 2);
        issues[0].Message.Should().Be("column 'open' holds 'maybe', but a BOOLEAN must be 0, 1, true or false");
        issues[1].Message.Should().Be("column 'geom' does not hold a readable GeoPackage geometry blob");
    }

    private async Task<ImportedTable> ImportGeoPackageAsync(string logicalName, string alterSql)
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-cells-{Guid.NewGuid():N}.gpkg");
        try
        {
            GeoPackageTestFiles.Create(path);
            await using (var sqlite = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await sqlite.OpenAsync();
                await using var alter = sqlite.CreateCommand();
                alter.CommandText = alterSql;
                await alter.ExecuteNonQueryAsync();
            }

            return await TryImportAsync(new ImportSource(logicalName, logicalName + ".gpkg", await File.ReadAllBytesAsync(path)) { TargetSrid = 4326 });
        }
        finally
        {
            await GeoPackageTestFiles.DeleteAsync(path);
        }
    }
}
