// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    private static readonly FeatureQuery SlowerThanTheServingTimeout = new()
    {
        SqlFilter = new SqlFragment("pg_sleep(@p0) IS NOT NULL", [0.7])
    };

    [IntegrationTest]
    public async Task StreamFeaturesAsync_ReadLongerThanTheServingStatementTimeout_CompletesUnderTheStatementBudget()
    {
        var servingSession = ServingTimeoutConnectionString();
        var reader = CreateReader(connectionString: servingSession);

        var streamed = new List<long>();
        await foreach (var feature in reader.StreamFeaturesAsync(
                           1, SlowerThanTheServingTimeout with { StatementBudget = TimeSpan.FromMinutes(1) }))
        {
            streamed.Add(feature.Id);
        }

        streamed.Should().Equal(1, 2);
        await using var connection = new NpgsqlConnection(servingSession);
        await connection.OpenAsync();
        await using var show = new NpgsqlCommand("SHOW statement_timeout", connection);
        (await show.ExecuteScalarAsync()).Should().Be("1s", "the budget lasts for the read's own transaction only");
    }

    [IntegrationTest]
    public async Task StreamFeaturesAsync_ReadLongerThanTheServingStatementTimeoutWithoutABudget_IsCancelled()
    {
        var reader = CreateReader(connectionString: ServingTimeoutConnectionString());

        var read = async () =>
        {
            await foreach (var _ in reader.StreamFeaturesAsync(1, SlowerThanTheServingTimeout))
            {
            }
        };

        (await read.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.QueryCanceled);
    }

    private string ServingTimeoutConnectionString()
    {
        var builder = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString) { MaxPoolSize = 1 };
        builder.Options = $"{builder.Options} -c statement_timeout=1s".Trim();
        return builder.ConnectionString;
    }
}
