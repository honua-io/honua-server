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
    private const string SessionTotalCount = "BuildSessionTotalCountSql";

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountSql_WholeTable_ScansOnlyWithoutATotalForTheSnapshot()
    {
        var sql = BuildCountSql(SessionTotalCount, new FeatureQuery());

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

        var sql = BuildCountSql(SessionTotalCount, query);

        sql.Should().StartWith("SELECT COUNT(*)::bigint FROM");
        sql.Should().NotContain("pg_current_snapshot").And.NotContain("__honua_total_basis");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void PlannerOptions_ReuseTableTotals_IsOnUnlessConfiguredOff(string? setting, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:ReuseTableTotals"] = setting })
            .Build();

        PostgresFeaturePlannerOptions.FromConfiguration(configuration).ReuseTableTotals.Should().Be(expected);
    }

    private static string BuildCountSql(string builder, FeatureQuery query)
        => typeof(PostgresStorageMappedFeatureReader)
            .GetMethod(builder, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(CreateReader(CreateResource()), [query])!
            .ToString()!;
}
