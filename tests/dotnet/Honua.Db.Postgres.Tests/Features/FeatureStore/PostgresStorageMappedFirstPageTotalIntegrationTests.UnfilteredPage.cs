// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTheory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task QueryAsync_QueuedFirstPointPage_ReadsItemsAndTotalTogether(int? offset)
    {
        SetAdmissionPressure(1);
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Limit = 100,
            Offset = offset,
            OrderBy = [new OrderByClause { Field = "id", Ascending = true }]
        };

        var page = await reader.QueryAsync(1, query);
        page.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
        page.Items[^1].Attributes["name"].Should().Be("point 100");
        page.TotalCount.Should().Be(252);
        page.HasMoreResults.Should().BeTrue();
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("__honua_matched_total", StringComparison.Ordinal));
        statements.Should().NotContain(sql => IsSeparateCount(sql));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    [InlineData(100)]
    public async Task QueryAsync_QueuedFirstPointPage_HandlesShortAndExactBoundaries(int count)
    {
        SetAdmissionPressure(1);
        await fixture.ExecuteAsync($"DELETE FROM {_schema}.points WHERE id > {count};");
        var reader = CreateReader("points", Reads.OnePass);
        // Only the row-number check and page size need parameters in the plan replay.
        var page = await reader.QueryAsync(1, new FeatureQuery { Limit = 100, ExcludeAttributes = true });

        page.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, count).Select(id => (long)id));
        page.TotalCount.Should().Be(count);
        page.HasMoreResults.Should().BeFalse();
        var statements = await PreparedStatementsAsync();
        var sql = statements.Single(statement => statement.Contains("__honua_matched_total", StringComparison.Ordinal));
        statements.Should().NotContain(sql => IsSeparateCount(sql));
        (await CountExecutionsAsync(sql, 100)).Should().Be(count == 100 ? 1 : 0);
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_QueuedFirstPointPage_CountsBeyondTheFilteredKeyBudget()
    {
        SetAdmissionPressure(1);
        var extra = PostgresStorageMappedFeatureReader.MaxFirstPageTotalMatches;
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.points (id, name)
                SELECT 1000 + n, 'more' FROM generate_series(1, {extra}) AS n;
            """);
        var reader = CreateReader("points", Reads.OnePass);
        var page = await reader.QueryAsync(1, new FeatureQuery { Limit = 1 });

        page.Items.Should().ContainSingle().Which.Id.Should().Be(1);
        page.TotalCount.Should().Be(extra + 252);
        page.HasMoreResults.Should().BeTrue();
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("__honua_matched_total", StringComparison.Ordinal));
        statements.Should().NotContain(sql => IsSeparateCount(sql));
        await AssertSessionRestoredAsync();
    }

    // A count of the whole table begins the statement, follows the rows it skips or follows a total its session may remember.
    private static bool IsSeparateCount(string sql) =>
        sql.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal) || sql.StartsWith("SELECT CASE WHEN tail.", StringComparison.Ordinal) ||
        sql.StartsWith("SELECT COALESCE(", StringComparison.Ordinal);

    private async Task<int> CountExecutionsAsync(string sql, int limit)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + sql, connection);
        command.Parameters.AddWithValue(limit);
        command.Parameters.AddWithValue(limit);
        using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        var count = FindAggregates(plan.RootElement[0].GetProperty("Plan")).Single();
        return count.GetProperty("Actual Loops").GetInt32();
    }

    private static IEnumerable<JsonElement> FindAggregates(JsonElement node)
    {
        if (node.GetProperty("Node Type").GetString() == "Aggregate")
        {
            yield return node;
        }

        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var aggregate in children.EnumerateArray().SelectMany(FindAggregates))
            {
                yield return aggregate;
            }
        }
    }

    [IntegrationTest]
    public async Task QueryAsync_BoundedLaterPointPages_ReadItemsAndExactTotalInOneStatement()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Limit = 100,
            OrderBy = [new OrderByClause { Field = "id", Ascending = true }]
        };

        var middle = await reader.QueryAsync(1, query with { Offset = 100 });
        middle.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(101, 100).Select(id => (long)id));
        middle.Items[0].Attributes["name"].Should().Be("point 101");
        middle.TotalCount.Should().Be(252);
        middle.HasMoreResults.Should().BeTrue();

        var last = await reader.QueryAsync(1, query with { Offset = 200 });
        last.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(201, 50).Select(id => (long)id).Append(900L).Append(901L));
        last.Items[^2].Attributes["name"].Should().Be("no geometry");
        last.Items[^1].Attributes["name"].Should().Be("empty");
        last.TotalCount.Should().Be(252);
        last.HasMoreResults.Should().BeFalse();
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("__honua_matched_total", StringComparison.Ordinal) &&
            sql.Contains("COUNT(*)", StringComparison.Ordinal));
        statements.Should().NotContain(sql => IsSeparateCount(sql));

        var empty = await reader.QueryAsync(1, query with { Offset = 300 });
        empty.Items.Should().BeEmpty();
        empty.TotalCount.Should().Be(252);
        empty.HasMoreResults.Should().BeFalse();
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_DeepPointPages_SeekAndCountInOneStatement()
    {
        await SeedDeepPageAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Offset = 10_000,
            Limit = 100,
            OrderBy = [new OrderByClause { Field = "id", Ascending = true }]
        };

        var middle = await reader.QueryAsync(1, query);
        middle.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(9749, 100).Select(n => 10000L + 2 * n));
        middle.TotalCount.Should().Be(10_252);
        middle.HasMoreResults.Should().BeTrue();
        var last = await reader.QueryAsync(1, query with { Offset = 10_251 });
        last.Items.Should().ContainSingle().Which.Id.Should().Be(30000);
        last.TotalCount.Should().Be(10_252);
        last.HasMoreResults.Should().BeFalse();

        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("key_seek", StringComparison.Ordinal) &&
            sql.Contains("__honua_matched_total", StringComparison.Ordinal));
        statements.Should().NotContain(sql => IsSeparateCount(sql));

        var past = await reader.QueryAsync(1, query with { Offset = 10_252 });
        past.Items.Should().BeEmpty();
        past.TotalCount.Should().Be(10_252);
        past.HasMoreResults.Should().BeFalse();
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains("key_seek", StringComparison.Ordinal) &&
            !sql.Contains("__honua_matched_total", StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_DeepPointPages_ReuseOneCountToSeekFromEitherEndOfSparseKeys()
    {
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.points (id, name)
                SELECT 10000 + 2 * n, 'point ' || n FROM generate_series(1, 20000) AS n;
            """);
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Limit = 5, ExcludeAttributes = true };
        foreach (var offset in new[] { 10_000, 10_125, 10_126, 20_247, 20_249 })
        {
            var page = await reader.QueryAsync(1, query with { Offset = offset });
            var size = Math.Min(5, 20_252 - offset);
            page.Items.Select(row => row.Id).Should()
                .Equal(Enumerable.Range(offset - 252 + 1, size).Select(n => 10000L + 2 * n));
            page.TotalCount.Should().Be(20_252);
            page.HasMoreResults.Should().Be(offset + size < 20_252);
        }

        var statements = await PreparedStatementsAsync();
        var sql = statements.Single(statement => statement.Contains("key_seek", StringComparison.Ordinal));
        sql.Should().Contain("DESC LIMIT 1").And.Contain("__honua_matched_total");
        sql.Split("COUNT(*)", StringSplitOptions.None).Should().HaveCount(2);
        statements.Should().NotContain(statement => IsSeparateCount(statement));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_DeepPointPagesAfterPrimaryKeyDrop_KeepDuplicateBoundaryAndTotal()
    {
        await SeedDeepPageAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Offset = 10_249, Limit = 2 };
        var before = await reader.QueryAsync(1, query);
        before.Items.Select(row => row.Id).Should().Equal(29996L, 29998L);

        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.points DROP CONSTRAINT points_pkey;
            INSERT INTO {_schema}.points SELECT * FROM {_schema}.points WHERE id = 29994;
            """);
        var after = await reader.QueryAsync(1, query);
        after.Items.Select(row => row.Id).Should().Equal(29994L, 29996L);
        after.TotalCount.Should().Be(10_253);
        after.HasMoreResults.Should().BeTrue();
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_DeepPointPages_RespectEnforcedPredicateAndDescendingOrder()
    {
        await SeedDeepPageAsync();
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Offset = 10_000, Limit = 2 };
        var filtered = await reader.QueryAsync(1, query with
        {
            EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [10000L])
        });
        filtered.Items.Should().BeEmpty();
        filtered.TotalCount.Should().Be(10_000);
        var descending = await reader.QueryAsync(1, query with
        {
            OrderBy = [new OrderByClause { Field = "id", Ascending = false }]
        });
        descending.Items.Select(row => row.Id).Should().Equal(901L, 900L);
        descending.TotalCount.Should().Be(10_252);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains("__honua_matched_total", StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_UnfilteredShortAndEmptyFirstPages_ReturnTheirOwnExactTotals()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery { Limit = 100 };
        await fixture.ExecuteAsync($"DELETE FROM {_schema}.points WHERE id > 1;");
        var page = await reader.QueryAsync(1, query);
        page.Items.Should().ContainSingle().Which.Id.Should().Be(1);
        page.TotalCount.Should().Be(1);
        page.HasMoreResults.Should().BeFalse();

        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains("COUNT(", StringComparison.OrdinalIgnoreCase));
        await fixture.ExecuteAsync($"DELETE FROM {_schema}.points;");
        var empty = await reader.QueryAsync(1, query);
        empty.Items.Should().BeEmpty();
        empty.TotalCount.Should().Be(0);
        empty.HasMoreResults.Should().BeFalse();
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task QueryAsync_UnfilteredPageWithEnforcedFilter_ExcludesHiddenRowsFromPageAndCount(int queuedWaiters)
    {
        SetAdmissionPressure(queuedWaiters);
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Limit = 100,
            EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [140L])
        };

        var page = await reader.QueryAsync(1, query);
        page.Items.Should().OnlyContain(row => row.Id > 140);
        page.TotalCount.Should().Be(112);
        page.HasMoreResults.Should().BeTrue();
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains("__honua_matched_total", StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }
}
