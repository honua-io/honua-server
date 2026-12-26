// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureDataAccessPagePlanTests
{
    [Fact]
    public void ShouldUseCustomPagePlan_BoundedDefaultOrderWithoutTransaction_ReturnsTrue()
    {
        var query = new FeatureQuery { Limit = 6, Offset = 0 };

        FeatureDataAccess.ShouldUseCustomPagePlan(query).Should().BeTrue();
    }

    [Theory]
    [InlineData("objectid")]
    [InlineData("OBJECTID")]
    [InlineData("object_id")]
    [InlineData("id")]
    public void HasDefaultObjectIdOrder_SingleAscendingDefaultNulls_ReturnsTrue(string field)
    {
        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause { Field = field, Ascending = true })
        };

        FeatureDataAccess.HasDefaultObjectIdOrder(query).Should().BeTrue();
    }

    [Fact]
    public void HasDefaultObjectIdOrder_NonDefaultSort_ReturnsFalse()
    {
        FeatureDataAccess.HasDefaultObjectIdOrder(new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause { Field = "objectid", Ascending = false })
        }).Should().BeFalse();

        FeatureDataAccess.HasDefaultObjectIdOrder(new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause { Field = "name", Ascending = true })
        }).Should().BeFalse();

        FeatureDataAccess.HasDefaultObjectIdOrder(new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause { Field = "id", Ascending = true, FieldType = MetadataV2FieldType.String })
        }).Should().BeFalse();
    }

    [Fact]
    public void ShouldUseCustomPagePlan_FilteredDistinctOrUnbounded_ReturnsFalse()
    {
        FeatureDataAccess.ShouldUseCustomPagePlan(new FeatureQuery { Limit = 6, Where = "name = 'a'" }).Should().BeFalse();
        FeatureDataAccess.ShouldUseCustomPagePlan(new FeatureQuery { Limit = 6, Distinct = true }).Should().BeFalse();
        FeatureDataAccess.ShouldUseCustomPagePlan(new FeatureQuery { Limit = FeatureDataAccess.MaxCustomPagePlanLimit + 1 }).Should().BeFalse();
        FeatureDataAccess.ShouldUseCustomPagePlan(new FeatureQuery { Limit = null }).Should().BeFalse();
    }

    [Fact]
    public void PrefixCustomPageSelect_MarksSelectWithoutAlteringSemantics()
    {
        FeatureDataAccess.PrefixCustomPageSelect("SELECT objectid FROM features WHERE layer_id = $1")
            .Should().Be("SELECT /* honua:custom-layer-page */ objectid FROM features WHERE layer_id = $1");
    }

    [Fact]
    public void CreateCustomPageQueryCommand_PreservesSqlTextForParameterBinders()
    {
        const string sql = "SELECT objectid FROM honua.features WHERE layer_id = $1 ORDER BY objectid ASC LIMIT $2 OFFSET $3";
        using var connection = new NpgsqlConnection();
        var request = new CachedPlanReadRequest
        {
            Connection = connection,
            Sql = sql,
            Behavior = System.Data.CommandBehavior.Default,
            CommandTimeoutSeconds = 30,
            Operation = "select_raw_geojson",
            ConfigureParameters = command =>
            {
                command.CommandText.Should().Be(sql);
                command.Parameters.AddWithValue(1);
                command.Parameters.AddWithValue(3);
                if (command.CommandText.Contains("OFFSET", StringComparison.Ordinal))
                {
                    command.Parameters.AddWithValue(0);
                }
            }
        };

        var batchCommand = FeatureDataAccess.CreateCustomPageQueryCommand(request);
        batchCommand.Parameters.Should().HaveCount(3);
    }
}
