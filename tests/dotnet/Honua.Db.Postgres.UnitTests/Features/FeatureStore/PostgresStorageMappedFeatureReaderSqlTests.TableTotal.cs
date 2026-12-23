// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.Configuration;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderSqlTests
{
    private enum CountStart
    {
        Scan,
        SessionTotal,
        SkippedRows,
        SessionTotalThenSkippedRows
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountSql_WholeTable_ScansOnlyWithoutATotalForTheSnapshot()
    {
        var sql = BuildCountSql(new FeatureQuery(), CountStart.SessionTotal);

        sql.Should().StartWith("SELECT COALESCE((SELECT CASE");
        sql.Should().Contain("pg_catalog.pg_backend_pid()").And.Contain("pg_catalog.pg_current_snapshot()");
        sql.Should().Contain("(SELECT COUNT(*)::bigint FROM \"secure_features\"))");
        sql.Should().Contain("AS __honua_total_basis");
        sql.Should().Contain("pg_catalog.to_regclass('\"secure_features\"')::pg_catalog.oid = '\"secure_features\"'::pg_catalog.regclass::pg_catalog.oid");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("enforced")]
    [InlineData("ids")]
    [InlineData("search")]
    public void BuildCountSql_FilteredRows_NeverUseTheTableTotal(string filter)
    {
        var query = filter switch
        {
            "enforced" => new FeatureQuery { EnforcedSqlFilter = new SqlFragment("\"name\" = @p0", ["a"]) },
            "ids" => new FeatureQuery { ObjectIds = [1L, 2L] },
            _ => new FeatureQuery
            {
                TextSearch = new FeatureTextSearch(["name"], [new FeatureSearchTerm[] { new("a", false) }])
            }
        };

        var sql = BuildCountSql(query, CountStart.SessionTotalThenSkippedRows);

        sql.Should().StartWith("SELECT COUNT(*)::bigint FROM");
        sql.Should().NotContain("pg_current_snapshot").And.NotContain("__honua_total_basis").And.NotContain("OFFSET");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountSql_WholeTableWithoutSkippedRows_StaysAPlainCount()
    {
        BuildCountSql(new FeatureQuery(), CountStart.Scan).Should().Be("SELECT COUNT(*)::bigint FROM \"secure_features\"");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountSql_SkippedRows_AddsTheRowsAfterThemOrCountsTheWholeTable()
    {
        var sql = BuildCountSql(new FeatureQuery(), CountStart.SkippedRows);

        WhitespaceRegex().Replace(sql, " ").Should().Be(SkippedRowsCount);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountSql_SkippedRowsOnAReusableSession_ScansOnlyWithoutATotalForTheSnapshot()
    {
        var sql = WhitespaceRegex().Replace(BuildCountSql(new FeatureQuery(), CountStart.SessionTotalThenSkippedRows), " ");

        sql.Should().StartWith("SELECT COALESCE((SELECT CASE");
        sql.Should().Contain($", ({SkippedRowsCount}))").And.Contain("AS __honua_total_basis");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("true")]
    public void PlannerOptions_ReuseTableTotals_IsOnByDefault(string? setting) =>
        ReadPlannerOptions(setting).ReuseTableTotals.Should().BeTrue();

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void PlannerOptions_ReuseTableTotals_CanBeTurnedOff() =>
        ReadPlannerOptions("false").ReuseTableTotals.Should().BeFalse();

    private static PostgresFeaturePlannerOptions ReadPlannerOptions(string? reuseTableTotals) =>
        PostgresFeaturePlannerOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:ReuseTableTotals"] = reuseTableTotals })
            .Build());

    private const string SkippedRowsCount =
        "SELECT CASE WHEN tail.remaining > 0 THEN $1::pg_catalog.int8 + tail.remaining " +
        "ELSE (SELECT COUNT(*)::bigint FROM \"secure_features\") END " +
        "FROM (SELECT COUNT(pg_catalog.num_nonnulls(rest.\"status\")) AS remaining " +
        "FROM (SELECT \"status\" FROM \"secure_features\" OFFSET $1::pg_catalog.int8) AS rest) AS tail";

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex WhitespaceRegex();

    private static string BuildCountSql(FeatureQuery query, CountStart start)
    {
        const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var reader = typeof(PostgresStorageMappedFeatureReader);
        var builder = reader.GetNestedType("SqlBuilder", BindingFlags.NonPublic)!;
        var sql = Activator.CreateInstance(builder)!;
        if (start is CountStart.SessionTotal or CountStart.SessionTotalThenSkippedRows)
        {
            builder.GetProperty("ReusesTableTotal", Members)!.SetValue(sql, true);
        }

        if (start is CountStart.SkippedRows or CountStart.SessionTotalThenSkippedRows)
        {
            var skipped = reader.GetNestedType("SkippedRows", BindingFlags.NonPublic)!;
            builder.GetProperty("SkippedRows", Members)!.SetValue(sql, Activator.CreateInstance(skipped, "\"status\"", 99_000L));
        }

        return reader.GetMethod("AppendCount", Members)!.Invoke(CreateReader(CreateResource()), [sql, query])!.ToString()!;
    }
}
