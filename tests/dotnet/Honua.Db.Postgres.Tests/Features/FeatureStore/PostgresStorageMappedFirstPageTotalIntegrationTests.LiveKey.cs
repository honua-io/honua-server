// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_SourceNamedPageKeys_ReturnsTheSamePageAndTotal()
    {
        await fixture.ExecuteAsync($"ALTER TABLE {_schema}.points RENAME TO page_keys");
        var query = Viewport(49, 2);

        var expected = await CreateReader("page_keys", Reads.PageThenCount).QueryAsync(1, query);
        var actual = await CreateReader("page_keys", Reads.OnePass).QueryAsync(1, query);

        AssertSameResult(actual, expected);
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_InheritedDuplicateKeys_SkipsTheParentKeyJoin()
    {
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.child_points () INHERITS ({_schema}.points);
            INSERT INTO {_schema}.child_points
                SELECT 1, 'outside', ST_SetSRID(ST_MakePoint(20, 1), 4326) FROM generate_series(1, 250);
            """);
        var query = Viewport(1, 0) with { Limit = 2 };

        var actual = await CreateReader("points", Reads.OnePass).QueryAsync(1, query);

        actual.Items.Select(item => item.Id).Should().Equal(1L, 2L);
        actual.TotalCount.Should().Be(2);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_WarmProbeAfterKeyDrop_UsesOrdinaryPageAndCount()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(49, 2);
        await ForceGenericPlanAsync();
        var expected = await reader.QueryAsync(1, query);
        var statements = await PreparedStatementsAsync();
        var counted = statements.Should().ContainSingle(sql => sql.Contains(OnePass, StringComparison.Ordinal)).Which;
        counted.Should().Contain(") AS page_keys USING (\"id\") LIMIT $");
        statements.Should().NotContain(sql => sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal));

        await fixture.ExecuteAsync($"ALTER TABLE {_schema}.points DROP CONSTRAINT points_pkey");
        var actual = await reader.QueryAsync(1, query);

        AssertSameResult(actual, expected);
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains("COUNT(*)::bigint", StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task QueryAsync_WarmProbeAfterNullKey_ReportsDriftInsteadOfEmptyOrHiddenRows(int maxX)
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(maxX, 0) with
        {
            EnforcedSqlFilter = new SqlFragment("\"name\" <> @p0", ["hidden"])
        };
        (await reader.QueryAsync(1, query)).TotalCount.Should().Be(maxX + 1);
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains(OnePass, StringComparison.Ordinal));

        // The rejoin would lose the first row and, in the wider viewport, replace it with the hidden row.
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.points DROP CONSTRAINT points_pkey;
            ALTER TABLE {_schema}.points ALTER COLUMN id DROP NOT NULL;
            UPDATE {_schema}.points SET id = NULL WHERE id = 1;
            INSERT INTO {_schema}.points SELECT 2, 'hidden', geom FROM {_schema}.points WHERE id = 2;
            """);
        var read = () => reader.QueryAsync(1, query);

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Columns.Should().Equal("id");
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryPageAsync_MissingKeyOnUnservedRow_ReportsDriftAndReleasesReader()
    {
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.points DROP CONSTRAINT points_pkey;
            ALTER TABLE {_schema}.points ALTER COLUMN id DROP NOT NULL;
            UPDATE {_schema}.points SET id = NULL WHERE id = 2;
            """);
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(1, 0) with { Limit = 1 };

        // The first point has a valid key. Only the row checked for the next page has a missing key.
        var read = () => reader.QueryPageAsync(1, query);

        var drift = (await read.Should().ThrowAsync<SourceSchemaDriftException>()).Which;
        drift.Columns.Should().Equal("id");
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_PhysicalColumnNamedLikeTheTotal_PreservesTheAttribute()
    {
        await fixture.ExecuteAsync($"ALTER TABLE {_schema}.points ADD __honua_matched_total text NOT NULL DEFAULT 'source'");
        var reader = CreateReader("points", Reads.OnePass, new MetadataV2Field
        {
            Name = "label",
            SourceColumn = "__honua_matched_total",
            Type = MetadataV2FieldType.String
        });

        var result = await reader.QueryAsync(1, Viewport(0, 0));

        result.TotalCount.Should().Be(1);
        result.Items.Should().ContainSingle().Which.Attributes["label"].Should().Be("source");
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
    }
}
