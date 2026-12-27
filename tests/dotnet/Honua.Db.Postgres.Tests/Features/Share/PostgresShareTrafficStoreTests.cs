// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Share.Domain;
using Honua.Db.Postgres.Features.Share;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Share;

[Collection("Database")]
public sealed class PostgresShareTrafficStoreTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task SummaryAndSeries_WithoutFilter_ReturnZeroTotalsWithout42P08()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresShareTrafficStoreTests));
        try
        {
            await EnsureTrafficTableAsync(schema);
            var provider = new PostgresShareExportStoreTests.TestConnectionProvider(fixture.DataSource, schema);
            var store = new PostgresShareTrafficStore(provider, schema);
            var query = new ShareTrafficQuery
            {
                ItemRef = null,
                PeriodStart = DateTimeOffset.Parse("2026-05-25T00:00:00Z", CultureInfo.InvariantCulture),
                PeriodEnd = DateTimeOffset.Parse("2026-05-25T02:00:00Z", CultureInfo.InvariantCulture),
                BucketDuration = TimeSpan.FromHours(1)
            };

            var summary = await store.GetSummaryAsync(query);
            var series = await store.GetSeriesAsync(query);

            summary.TotalRequests.Should().Be(0);
            series.Buckets.Should().HaveCount(2);
            series.Buckets.Should().OnlyContain(bucket => bucket.Total == 0);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task EnsureTrafficTableAsync(string schema)
    {
        var path = Path.Join(
            PostgresShareExportStoreTests.FindRepoRoot(),
            "src",
            "Honua.Server",
            "Migrations",
            "037_CreateShareExportTraffic.sql");
        var sql = (await File.ReadAllTextAsync(path)).Replace("honua.", $"\"{schema}\".", StringComparison.Ordinal);

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
