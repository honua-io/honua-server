// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_BoundedUnfilteredPage_ReadsItemsAndExactTotalInOneStatement()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Limit = 100,
            OrderBy = [new OrderByClause { Field = "id", Ascending = true }]
        };

        var first = await reader.QueryAsync(1, query);
        first.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 100).Select(id => (long)id));
        first.TotalCount.Should().Be(252);
        first.HasMoreResults.Should().BeTrue();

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
        statements.Should().NotContain(sql => sql.StartsWith("SELECT COUNT(*)", StringComparison.Ordinal));

        var empty = await reader.QueryAsync(1, query with { Offset = 300 });
        empty.Items.Should().BeEmpty();
        empty.TotalCount.Should().Be(252);
        empty.HasMoreResults.Should().BeFalse();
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

        await fixture.ExecuteAsync($"DELETE FROM {_schema}.points;");
        var empty = await reader.QueryAsync(1, query);
        empty.Items.Should().BeEmpty();
        empty.TotalCount.Should().Be(0);
        empty.HasMoreResults.Should().BeFalse();
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_UnfilteredPageWithEnforcedFilter_ExcludesHiddenRowsFromPageAndCount()
    {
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
