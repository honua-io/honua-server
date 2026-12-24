// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class HavingComparisonOperatorSqlTests
{
    [UnitTheory]
    [InlineData(HavingComparisonOperator.Equal, "=")]
    [InlineData(HavingComparisonOperator.NotEqual, "<>")]
    [InlineData(HavingComparisonOperator.GreaterThan, ">")]
    [InlineData(HavingComparisonOperator.GreaterThanOrEqual, ">=")]
    [InlineData(HavingComparisonOperator.LessThan, "<")]
    [InlineData(HavingComparisonOperator.LessThanOrEqual, "<=")]
    public void ToSql_WritesEachComparison(HavingComparisonOperator comparison, string sql)
        => comparison.ToSql().Should().Be(sql);

    [UnitTest]
    public void ToSql_RefusesAnUndefinedComparison()
        => FluentActions.Invoking(() => ((HavingComparisonOperator)99).ToSql()).Should().Throw<NotSupportedException>();
}
