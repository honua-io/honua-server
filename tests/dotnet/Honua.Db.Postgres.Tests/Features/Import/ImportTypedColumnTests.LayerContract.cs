// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReplaceRepeatsTheKeyOfAPublishedLayer_KeepsTheRows()
    {
        var dataset = await CreateKeyedDatasetAsync("layer_key");
        var created = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((10, "a"), (11, "b")));
        await fixture.ApplyGlobalSeedSqlAsync($"""
            INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid, primary_key_column)
            SELECT COALESCE(max(layer_id), 0) + 100000, 'keyed', '{dataset.Schema}', '{created.PhysicalTableName}', 'Point', 4326, 4326, 'parcel'
            FROM honua.layers;
            """);
        try
        {
            var refused = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((12, "c"), (12, "d")));

            (await dataset.ScalarAsync("SELECT string_agg(parcel::text, ',' ORDER BY parcel) FROM {0}")).Should().Be("10,11");
            refused.Success.Should().BeFalse();
            refused.ErrorCode.Should().Be(ImportValidationErrorCodes.PublicationRefused);
            refused.ErrorMessage.Should().Contain("Key column 'parcel' repeats or is null");

            var accepted = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((12, "c"), (13, "d")));
            accepted.Success.Should().BeTrue(accepted.ErrorMessage);
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{dataset.Schema}';");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_PublishedLayerReadsAnotherGeometryColumn_KeepsTheRows()
    {
        var dataset = await CreateKeyedDatasetAsync("layer_geometry");
        var created = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((10, "a")));
        await fixture.ApplyGlobalSeedSqlAsync($"""
            ALTER TABLE "{dataset.Schema}"."{created.PhysicalTableName}" RENAME COLUMN geometry TO geom;
            INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_column, geometry_type, srid, storage_srid, primary_key_column)
            SELECT COALESCE(max(layer_id), 0) + 100000, 'shapes', '{dataset.Schema}', '{created.PhysicalTableName}', 'geom', 'Point', 4326, 4326, 'parcel'
            FROM honua.layers;
            """);
        try
        {
            var refused = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((12, "c")));

            (await dataset.ScalarAsync("SELECT string_agg(parcel::text, ',') FROM {0}")).Should().Be("10");
            refused.Success.Should().BeFalse();
            refused.ErrorMessage.Should().Contain("reads its geometry from column 'geom'");
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{dataset.Schema}';");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReplacementIsAdmitted_WithItsGeometryTypeWhileReadersStillHaveTheEarlierRows()
    {
        var dataset = await CreateKeyedDatasetAsync("admission_readers");
        await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((10, "a")));
        string? readDuringAdmission = null;
        object? admittedType = null;
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Parcels((12, "c"))));

        var replaced = await dataset.Service.ImportFileAsync(dataset.Request(stream, ImportLoadMode.Replace) with
        {
            ReplacementAdmission = async (scope, _) =>
            {
                var transaction = (NpgsqlTransaction)scope.Transaction;
                await using var type = new NpgsqlCommand(
                    "SELECT type FROM geometry_columns WHERE f_table_schema = @schema AND f_table_name = @table",
                    transaction.Connection, transaction);
                type.Parameters.AddWithValue("schema", dataset.Schema);
                type.Parameters.AddWithValue("table", scope.StagingTable!);
                admittedType = await type.ExecuteScalarAsync(CancellationToken.None);
                readDuringAdmission = await dataset.ScalarAsync("SET lock_timeout = '2s'; SELECT string_agg(parcel::text, ',') FROM {0}");
            }
        });

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        admittedType.Should().Be("POINT");
        readDuringAdmission.Should().Be("10");
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text, ',') FROM {0}")).Should().Be("12");
    }

    [IntegrationTheory]
    [InlineData("ADD CONSTRAINT honua_import_geometry_type")]
    [InlineData("honua.ensure_import_upsert_key")]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReplacementReadsEveryNewRow_WhileReadersStillHaveTheEarlierRows(string pass)
    {
        var dataset = await CreateKeyedDatasetAsync("pass_readers");
        await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((10, "a")), "parcel");
        string? readDuringThePass = null;
        using (new DatabaseCommandObserver(command =>
        {
            if (readDuringThePass is null && command.Contains(pass, StringComparison.Ordinal))
            {
                readDuringThePass = dataset.ReadParcelsUnlessLocked();
            }
        }))
        {
            var replaced = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((12, "c")), "parcel");
            replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        }

        readDuringThePass.Should().Be("10");
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text, ',') FROM {0}")).Should().Be("12");
        (await dataset.ScalarAsync("""
            SELECT string_agg(relname, ',') FROM pg_index JOIN pg_class ON pg_class.oid = indexrelid
            WHERE indrelid = '{0}'::regclass AND indisunique AND NOT indisprimary
            """)).Should().EndWith("_import_key").And.NotContain("staging");
    }
}
