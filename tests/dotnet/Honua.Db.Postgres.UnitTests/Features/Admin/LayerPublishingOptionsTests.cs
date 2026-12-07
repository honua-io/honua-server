// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed class LayerPublishingOptionsTests
{
    [UnitTheory]
    [InlineData(0L, 300)]
    [InlineData(10_001L, 300)]
    [InlineData(1_500_000L, 300)]
    [InlineData(5_000_000L, 1_000)]
    [InlineData(20_000_000L, 4_000)]
    [InlineData(500_000_000L, 14_400)]
    public void AsyncBudget_GrowsWithRowsBetweenTheFixedBudgetAndTheCeiling(long rows, int expectedSeconds)
    {
        new LayerPublishingOptions().GetAsyncMaterializationTimeoutSeconds(rows).Should().Be(expectedSeconds);
    }

    [UnitTheory]
    [InlineData(300, 299, false)]
    [InlineData(300, 300, true)]
    [InlineData(300, LayerPublishingOptions.MaximumAsyncMaterializationTimeoutCeilingSeconds, true)]
    [InlineData(300, LayerPublishingOptions.MaximumAsyncMaterializationTimeoutCeilingSeconds + 1, false)]
    public void AsyncBudgetCeiling_IsValidatedBetweenTheFixedBudgetAndTheMaximum(int fixedSeconds, int ceilingSeconds, bool valid)
    {
        var options = new LayerPublishingOptions
        {
            MaterializationTimeoutSeconds = fixedSeconds,
            AsyncMaterializationTimeoutCeilingSeconds = ceilingSeconds
        };

        options.HasValidAsyncMaterializationTimeoutCeiling().Should().Be(valid);
    }
}
