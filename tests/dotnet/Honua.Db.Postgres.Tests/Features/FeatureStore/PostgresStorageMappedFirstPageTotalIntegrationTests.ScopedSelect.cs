// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_LongEnforcedFilter_PreservesLiteralAndParameterWithOneScopedPrefix()
    {
        var literal = new string('x', 16_384) + "''; /* quoted */ --";
        var query = Viewport(49, 4) with
        {
            EnforcedSqlFilter = new SqlFragment($"\"name\" <> '{literal}' AND \"id\" > @p0", [140L])
        };

        var expected = await CreateReader("points", Reads.PageThenCount).QueryAsync(1, query);
        var actual = await CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        AssertSameResult(actual, expected);
        actual.TotalCount.Should().Be(110);
        actual.Items[0].Id.Should().Be(141);
        var statements = await PreparedStatementsAsync();
        var scoped = statements.Should().ContainSingle(sql => sql.Contains(OnePass, StringComparison.Ordinal)).Which;
        scoped.Should().StartWith($"SELECT ALL /* {OnePass} */ \"id\"::bigint AS objectid,");
        scoped.Should().Contain(OnePass, Exactly.Once());
        scoped.Should().Contain($"'{literal}' AND \"id\" > $");
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData("TRUE /* honua:first-page-total */")]
    [InlineData("TRUE; SELECT 1")]
    public async Task QueryAsync_UnsafeEnforcedFilter_RejectsCommentsAndStatementSeparators(string filter)
    {
        var query = Viewport(49, 4) with { EnforcedSqlFilter = new SqlFragment(filter, []) };
        var read = () => CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        await read.Should().ThrowAsync<ArgumentException>();
        await AssertSessionRestoredAsync();
    }
}
