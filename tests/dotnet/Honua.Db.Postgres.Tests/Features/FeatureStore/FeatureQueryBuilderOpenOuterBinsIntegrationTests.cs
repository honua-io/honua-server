// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Microsoft.Extensions.ObjectPool;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class FeatureQueryBuilderOpenOuterBinsIntegrationTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData("62405142060490169", "62405142060499991")]
    [InlineData("1", "9007199254740993")]
    [InlineData("0.12345678901234567891", "0.98765432109876543219")]
    public async Task OpenOuterBins_CountTheObservedMinimumAndMaximum(string minimum, string maximum)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("OpenOuterBins");
        try
        {
            await fixture.ExecuteAsync($$"""
                CREATE TABLE {{schema}}.features (
                    objectid bigint PRIMARY KEY, layer_id integer, attributes jsonb);
                INSERT INTO {{schema}}.features VALUES
                    (1, 1, '{"measure": {{minimum}}}'),
                    (2, 1, '{"measure": {{maximum}}}'),
                    (3, 1, '{"measure": "NaN"}'),
                    (4, 1, '{"measure": null}');
                """);

            var counts = await ReadBinCountsAsync(schema, minimum, maximum);

            counts.Should().Equal(new Dictionary<int, long> { [0] = 1, [1] = 1 });
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task<Dictionary<int, long>> ReadBinCountsAsync(string schema, string minimum, string maximum)
    {
        var lower = double.Parse(minimum, CultureInfo.InvariantCulture);
        var upper = double.Parse(maximum, CultureInfo.InvariantCulture);
        var pool = new DefaultObjectPoolProvider().Create(
            new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy());
        var query = new FeatureQueryBuilder(pool, new GeometryProcessor(), schema).BuildBinsQuery(1, new FeatureQuery(), new BinDefinition
        {
            Type = BinType.FixedBoundaries,
            Field = "measure",
            Boundaries = ImmutableArray.Create(lower, lower + ((upper - lower) / 2), upper),
            OuterBinsAreOpen = true
        });

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        command.Parameters.AddWithValue(1);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        var counts = new Dictionary<int, long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            counts.Add(reader.GetInt32(reader.GetOrdinal("bin_idx")), reader.GetInt64(reader.GetOrdinal("count")));
        }

        return counts;
    }
}
