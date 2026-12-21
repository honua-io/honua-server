// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore.Domain;

[Trait("Tier", "Fast")]
public sealed class FeatureQueryPageProbeTests
{
    [UnitTest]
    public void WithProbeRow_NegativeLimit_KeepsLimit()
    {
        Assert.Equal(-1, FeatureQueryPageProbe.WithProbeRow(new FeatureQuery { Limit = -1 }).Limit);
    }

    [UnitTest]
    public void WithProbeRow_ZeroLimit_ProbesOneRow()
    {
        Assert.Equal(1, FeatureQueryPageProbe.WithProbeRow(new FeatureQuery { Limit = 0 }).Limit);
    }

    [UnitTest]
    public void WithProbeRow_MaxLimit_DoesNotOverflow()
    {
        Assert.Equal(int.MaxValue, FeatureQueryPageProbe.WithProbeRow(new FeatureQuery { Limit = int.MaxValue }).Limit);
    }

    [UnitTest]
    public void TrimProbeRow_NegativeLimitWithNoRows_ReportsNoMoreRows()
    {
        var (features, hasMore) = FeatureQueryPageProbe.TrimProbeRow(requestedLimit: -1, ImmutableArray<Feature>.Empty);

        Assert.False(hasMore);
        Assert.Empty(features);
    }

    [UnitTest]
    public void TrimProbeRow_ZeroLimitWithProbeRow_ReportsMoreRowsAndDropsProbeRow()
    {
        var row = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty);

        var (features, hasMore) = FeatureQueryPageProbe.TrimProbeRow(requestedLimit: 0, [row]);

        Assert.True(hasMore);
        Assert.Empty(features);
    }

    [UnitTest]
    public void HasMoreAfterPage_OffsetNearIntMax_DoesNotOverflow()
    {
        Assert.False(FeatureQueryPageTotals.HasMoreAfterPage(totalCount: int.MaxValue, requestedOffset: int.MaxValue - 1, pageCount: 2));
    }

    [UnitTest]
    public void HasMoreAfterPage_NegativeOffset_CountsFromZero()
    {
        Assert.False(FeatureQueryPageTotals.HasMoreAfterPage(totalCount: 2, requestedOffset: -5, pageCount: 2));
        Assert.True(FeatureQueryPageTotals.HasMoreAfterPage(totalCount: 3, requestedOffset: -5, pageCount: 2));
    }
}
