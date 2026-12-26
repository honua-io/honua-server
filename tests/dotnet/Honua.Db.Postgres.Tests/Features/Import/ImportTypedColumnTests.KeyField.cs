// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReplaceOfKeyedDataset_KeepsObjectIdsOfSurvivingKeysAndNeverReusesDroppedIds()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_replace");
        (await dataset.LoadAsync(ImportLoadMode.CreateOnly, Parcels((10, "a"), (20, "b"), (30, "c")), "parcel"))
            .Success.Should().BeTrue();

        var replaced = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((30, "c2"), (10, "a2"), (40, "d")));

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        replaced.KeyField.Should().Be("parcel");
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text || ':' || id::text || ':' || name, ',' ORDER BY parcel) FROM {0}"))
            .Should().Be("10:1:a2,30:3:c2,40:4:d");

        (await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((10, "a3"), (50, "e")))).Success.Should().BeTrue();
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text || ':' || id::text, ',' ORDER BY parcel) FROM {0}"))
            .Should().Be("10:1,50:5");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_KeyFieldOtherThanTheStoredOne_IsRefusedNamingBothAndChangesNothing()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_mismatch");
        (await dataset.LoadAsync(ImportLoadMode.CreateOnly, Parcels((10, "a")), "parcel")).Success.Should().BeTrue();

        var refused = await dataset.LoadAsync(ImportLoadMode.Replace, Parcels((20, "b")), "name");

        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("'parcel'").And.Contain("'name'");
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text, ',') FROM {0}")).Should().Be("10");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_IntegerKeyValues_CompareExactlyAndRejectTextEmptyAndRepeatedKeys()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_exact");
        const string rows = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":1,"name":"one"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":2,"name":"two"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":3,"name":"three"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":4,"name":"four"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":"text","name":"text"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":1,"name":"repeat"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":null,"name":"empty"}}]}
            """;

        var created = await dataset.LoadAsync(ImportLoadMode.CreateOnly, rows, "parcel");

        created.Success.Should().BeTrue(created.ErrorMessage);
        created.FeatureCount.Should().Be(4);
        const string leadingZeroText = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"parcel":"01","name":"leading-zero"}}]}
            """;
        (await dataset.LoadAsync(ImportLoadMode.Append, leadingZeroText)).FeatureCount.Should().Be(0);
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text || ':' || name, ',' ORDER BY parcel) FROM {0}"))
            .Should().Be("1:one,2:two,3:three,4:four");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CsvWholeNumberKey_MatchesAWholeDecimalValue()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_csv");
        (await dataset.LoadAsync(
            ImportLoadMode.CreateOnly, new SourceFile("parcel,name,longitude,latitude\n1,a,-157.1,21.3\n2,b,-157.2,21.3\n", "base.csv"), "parcel"))
            .Success.Should().BeTrue();

        var replaced = await dataset.LoadAsync(
            ImportLoadMode.Replace, new SourceFile("parcel,name,longitude,latitude\n2,b2,-157.2,21.3\n1.0,a2,-157.1,21.3\n", "next.csv"));

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        (await dataset.ScalarAsync("SELECT string_agg(properties->>'parcel' || ':' || id::text || ':' || name, ',' ORDER BY id) FROM {0}"))
            .Should().Be("1:1:a2,2:2:b2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendRepeatingAStoredKey_IsRefusedAndAppendsNothing()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_append");
        (await dataset.LoadAsync(ImportLoadMode.CreateOnly, Parcels((10, "a"), (20, "b")), "parcel")).Success.Should().BeTrue();

        var refused = await dataset.LoadAsync(ImportLoadMode.Append, Parcels((30, "c"), (20, "b2")));

        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("'20'");
        (await dataset.ScalarAsync("SELECT count(*)::text FROM {0}")).Should().Be("2");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UpsertSetsTheKeyOnceAndLaterUpsertsUseIt()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_upsert");
        (await dataset.LoadAsync(ImportLoadMode.CreateOnly, Parcels((10, "a"), (20, "b")))).KeyField.Should().BeNull();

        var keyed = await dataset.LoadAsync(ImportLoadMode.Upsert, Parcels((20, "b2")), "parcel");
        var reused = await dataset.LoadAsync(ImportLoadMode.Upsert, Parcels((10, "a2"), (30, "c")));

        keyed.Success.Should().BeTrue(keyed.ErrorMessage);
        keyed.KeyField.Should().Be("parcel");
        reused.Success.Should().BeTrue(reused.ErrorMessage);
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text || ':' || name, ',' ORDER BY parcel) FROM {0}"))
            .Should().Be("10:a2,20:b2,30:c");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_UpsertSettingAWholeNumberKey_MatchesStoredValuesWrittenAsDecimalText()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_adopt");
        (await dataset.LoadAsync(
            ImportLoadMode.CreateOnly, new SourceFile("parcel,name,longitude,latitude\n10,a,-157.1,21.3\n20,b,-157.2,21.3\n", "base.csv")))
            .Success.Should().BeTrue();
        await dataset.ScalarAsync("UPDATE {0} SET properties = jsonb_set(properties, '{{parcel}}', '\"10.0\"') WHERE name = 'a'");

        var upserted = await dataset.LoadAsync(ImportLoadMode.Upsert, Parcels((10, "a2")), "parcel");

        upserted.Success.Should().BeTrue(upserted.ErrorMessage);
        (await dataset.ScalarAsync("SELECT string_agg(properties->>'parcel' || ':' || name, ',' ORDER BY id) FROM {0}"))
            .Should().Be("10:a2,20:b");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CompositeKeyUpsertAndReplace_MatchesAllPartsAndKeepsObjectIds()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_composite");
        const string initial = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,1]},"properties":{"parcel":10,"unit":"A","name":"ten-a"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"parcel":10,"unit":"B","name":"ten-b"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[2,1]},"properties":{"parcel":20,"unit":"A","name":"twenty-a"}}]}
            """;
        var created = await dataset.LoadAsync(ImportLoadMode.CreateOnly, initial, "parcel,unit");
        created.Success.Should().BeTrue(created.ErrorMessage);
        created.KeyField.Should().Be("parcel,unit");

        const string upsert = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"parcel":10,"unit":"B","name":"ten-b2"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,1]},"properties":{"parcel":20,"unit":"B","name":"twenty-b"}}]}
            """;
        var upserted = await dataset.LoadAsync(ImportLoadMode.Upsert, upsert);
        upserted.Success.Should().BeTrue(upserted.ErrorMessage);

        const string replace = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[2,1]},"properties":{"parcel":20,"unit":"A","name":"twenty-a2"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,1]},"properties":{"parcel":10,"unit":"A","name":"ten-a2"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[4,1]},"properties":{"parcel":30,"unit":"C","name":"thirty-c"}}]}
            """;
        var replaced = await dataset.LoadAsync(ImportLoadMode.Replace, replace);
        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        (await dataset.ScalarAsync("SELECT string_agg(parcel::text || ':' || unit || ':' || id::text || ':' || name, ',' ORDER BY parcel, unit) FROM {0}"))
            .Should().Be("10:A:1:ten-a2,20:A:3:twenty-a2,30:C:6:thirty-c");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CompositeKeyDifferentOrder_IsRefusedNamingBoth()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_composite_order");
        const string initial = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,1]},"properties":{"parcel":10,"unit":"A","name":"one"}}]}
            """;
        (await dataset.LoadAsync(ImportLoadMode.CreateOnly, initial, "parcel,unit")).Success.Should().BeTrue();

        var refused = await dataset.LoadAsync(ImportLoadMode.Replace, initial, "unit,parcel");

        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("'parcel,unit'").And.Contain("'unit,parcel'");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_CompositeKeyAppendRepeatingTuple_IsRefused()
    {
        var dataset = await CreateKeyedDatasetAsync("keyed_composite_append");
        const string initial = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,1]},"properties":{"parcel":10,"unit":"A","name":"one"}}]}
            """;
        (await dataset.LoadAsync(ImportLoadMode.CreateOnly, initial, "parcel,unit")).Success.Should().BeTrue();

        const string repeated = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0,1]},"properties":{"parcel":10,"unit":"A","name":"dup"}}]}
            """;
        var refused = await dataset.LoadAsync(ImportLoadMode.Append, repeated);

        refused.Success.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("'10,A'");
    }

    private static string Parcels(params (long Parcel, string Name)[] parcels)
        => "{\"type\":\"FeatureCollection\",\"features\":[" + string.Join(",", parcels.Select(static (parcel, index) => string.Create(
            CultureInfo.InvariantCulture,
            $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[{{{index}}},1]},"properties":{"parcel":{{{parcel.Parcel}}},"name":"{{{parcel.Name}}}"}}"""))) + "]}";

    private async Task<KeyedDataset> CreateKeyedDatasetAsync(string logicalName)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        await InstallImportFunctionsAsync();
        var provider = new TestConnectionProvider(fixture.DataSource, schema);
        var service = new StreamingFileImportService(
            provider,
            new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
            new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));
        return new KeyedDataset(service, fixture, (schema, logicalName));
    }

    private sealed record SourceFile(string Content, string Name = "parcels.geojson")
    {
        public static implicit operator SourceFile(string geoJson) => new(geoJson);
    }

    private sealed class KeyedDataset(StreamingFileImportService service, PostgresFixture database, (string Schema, string LogicalName) target)
    {
        private string _physicalTable = string.Empty;

        public StreamingFileImportService Service => service;

        public string Schema => target.Schema;

        public ImportRequest Request(Stream stream, ImportLoadMode mode, string fileName = "parcels.geojson") => new()
        {
            FileStream = stream,
            FileName = fileName,
            TableName = target.LogicalName,
            TargetSchema = target.Schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
            LoadMode = mode
        };

        public ImportProgress Job(string jobId)
            => ImportProgress.CreateInitial(jobId, target.LogicalName, SupportedFileFormat.GeoJson) with
            {
                TargetSchema = target.Schema,
                LoadMode = ImportLoadMode.Replace
            };

        public async Task<ImportResult> LoadAsync(ImportLoadMode mode, SourceFile file, string? keyField = null)
        {
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(file.Content));
            var result = await service.ImportFileAsync(Request(stream, mode, file.Name) with
            {
                KeyColumns = keyField is null ? [] : keyField.Split(',', StringSplitOptions.TrimEntries),
            });
            _physicalTable = result.PhysicalTableName ?? _physicalTable;
            return result;
        }

        public string ReadParcelsUnlessLocked()
        {
            using var connection = database.DataSource.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"SET lock_timeout = '2s'; SELECT string_agg(parcel::text, ',') FROM \"{target.Schema}\".\"{_physicalTable}\"";
            try
            {
                return (string)command.ExecuteScalar()!;
            }
            catch (PostgresException locked) when (locked.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return "locked";
            }
        }

        public async Task<string?> ScalarAsync(string sqlFormat)
        {
            await using var connection = await database.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = string.Format(CultureInfo.InvariantCulture, sqlFormat, $"\"{target.Schema}\".\"{_physicalTable}\"");
            return await command.ExecuteScalarAsync() as string;
        }
    }
}
