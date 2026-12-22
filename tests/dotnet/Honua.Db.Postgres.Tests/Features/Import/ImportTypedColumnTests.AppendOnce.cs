// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    private const string OnePlace = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[5,6]},"properties":{"name":"next","pop":3,"kind":"town"}}]}
        """;

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendAttemptedAgainAfterItsRowsCommitted_AddsThemOnceAndFinishes()
    {
        var target = await CreateAppendTargetAsync("append_once", "places.geojson", WholeNumberPopulation);
        var first = await target.AppendAsync("next.geojson", OnePlace, "job-1");
        await ScalarAsync(target, "ALTER TABLE {0} DROP COLUMN kind");

        var retry = await target.AppendAsync("next.geojson", OnePlace, "job-1");

        first.Success.Should().BeTrue(first.ErrorMessage);
        first.Warnings.Should().NotContain(warning => warning.Contains("already added", StringComparison.Ordinal));
        retry.Success.Should().BeTrue(retry.ErrorMessage);
        retry.FeatureCount.Should().Be(1);
        retry.Warnings.Should().ContainSingle(warning => warning.Contains("already added these rows", StringComparison.Ordinal));
        (await ScalarAsync(target, "SELECT count(*)::text || '/' || count(kind)::text FROM {0}"))
            .Should().Be("3/1", "the retry adds no rows but completes the columns the interrupted attempt had left out");
        (await ScalarAsync(target, "SELECT to_regclass('\"{1}\".\"{2}__staging\"')::text")).Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendsWithDifferentOrNoIdentity_EachAddTheirRows()
    {
        var target = await CreateAppendTargetAsync("append_each", "places.geojson", WholeNumberPopulation);

        foreach (var appendOnceId in new[] { "job-1", "job-2", null, null })
        {
            var appended = await target.AppendAsync("next.geojson", OnePlace, appendOnceId);
            appended.Success.Should().BeTrue(appended.ErrorMessage);
        }

        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("6");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendIntoTableWithoutRegistryRow_IsStillAddedOnce()
    {
        var target = await CreateAppendTargetAsync("append_unregistered", "places.geojson", WholeNumberPopulation);
        (await RegistryRowsAsync(target, "DELETE FROM {0} WHERE schema_name = @schema")).Should().Be(1);

        await target.AppendAsync("next.geojson", OnePlace, "job-1");
        await target.AppendAsync("next.geojson", OnePlace, "job-1");

        (await ScalarAsync(target, "SELECT count(*)::text FROM {0}")).Should().Be("3");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_FirstAppendSetsAKey_CommitsTheKeyWithTheRowsSoARetryFinishes()
    {
        var target = await CreateAppendTargetAsync("append_keyed", "places.geojson", WholeNumberPopulation);
        object? keyAtCommit = null;
        var request = new ImportRequest
        {
            FileName = "keyed.geojson",
            TableName = "append_keyed_new",
            TargetSchema = target.Schema,
            SourceSrid = 4326,
            TargetSrid = 4326,
            LoadMode = ImportLoadMode.Append,
            AppendOnceId = "job-1",
            KeyColumns = ["name"],
            CommitParticipant = async (scope, cancellationToken) =>
            {
                var transaction = (NpgsqlTransaction)scope.Transaction;
                await using var command = new NpgsqlCommand(
                    "SELECT key_field FROM honua.imported_dataset_spatial_metadata WHERE schema_name = @schema AND table_name = @table",
                    transaction.Connection, transaction);
                command.Parameters.AddWithValue("schema", scope.Schema);
                command.Parameters.AddWithValue("table", scope.PhysicalTable);
                keyAtCommit = await command.ExecuteScalarAsync(cancellationToken);
            }
        };

        await using var firstFile = new MemoryStream(Encoding.UTF8.GetBytes(OnePlace));
        var first = await target.Service.ImportFileAsync(request with { FileStream = firstFile });
        await using var sameFile = new MemoryStream(Encoding.UTF8.GetBytes(OnePlace));
        var retry = await target.Service.ImportFileAsync(request with { FileStream = sameFile });

        first.Success.Should().BeTrue(first.ErrorMessage);
        keyAtCommit.Should().Be("name", "a server that stops right after the commit leaves the key recorded");
        retry.Success.Should().BeTrue(retry.ErrorMessage);
        retry.Warnings.Should().Contain(warning => warning.Contains("already added these rows", StringComparison.Ordinal));
    }

    private async Task<int> RegistryRowsAsync(AppendTarget target, string sqlFormat)
    {
        await using var command = fixture.DataSource.CreateCommand(string.Format(
            CultureInfo.InvariantCulture, sqlFormat, "honua.imported_dataset_spatial_metadata"));
        command.Parameters.AddWithValue("schema", target.Schema);
        return await command.ExecuteNonQueryAsync();
    }
}
