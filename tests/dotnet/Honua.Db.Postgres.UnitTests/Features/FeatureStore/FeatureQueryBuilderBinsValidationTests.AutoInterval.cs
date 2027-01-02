// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Postgres.Tests.Features.FeatureStore;

public sealed partial class FeatureQueryBuilderBinsValidationTests
{
    [UnitTest]
    public void BuildBinsQuery_AutoInterval_ClampsWidthBucketWithoutFixedOffsetAndGuardsConstantRange()
    {
        var builder = CreateBuilder();

        var result = builder.BuildBinsQuery(1, new FeatureQuery(), new BinDefinition
        {
            Type = BinType.AutoInterval,
            Field = "price",
            NumBins = 10
        });

        result.Sql.Should().NotContain("+ 0.0001");
        result.Sql.Should().Contain("CASE WHEN range.min_val = range.max_val THEN 1 ELSE LEAST(width_bucket(");
        result.Sql.Should().Contain(", range.min_val, range.max_val, 10), 10) END");
    }
}
