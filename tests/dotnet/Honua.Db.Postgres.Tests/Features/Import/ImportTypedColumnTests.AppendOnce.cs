// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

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

    private async Task<int> RegistryRowsAsync(AppendTarget target, string sqlFormat)
    {
        await using var command = fixture.DataSource.CreateCommand(string.Format(
            CultureInfo.InvariantCulture, sqlFormat, "honua.imported_dataset_spatial_metadata"));
        command.Parameters.AddWithValue("schema", target.Schema);
        return await command.ExecuteNonQueryAsync();
    }
}
