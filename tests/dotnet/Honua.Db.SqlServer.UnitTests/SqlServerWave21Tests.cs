// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.TestKit.Attributes;

namespace Honua.Db.SqlServer.Tests;

[Trait("Tier", "Fast")]
public sealed class SqlServerWave21Tests
{
    [UnitTest]
    public void BuildProbeQuery_NegativeLimit_DoesNotIncrementLimit()
    {
        var query = new FeatureQuery { Limit = -1 };

        var probe = SqlServerFeatureStore.BuildProbeQuery(query);

        Assert.Equal(-1, probe.Limit);
    }

    [UnitTest]
    public void BuildProbeQuery_ZeroLimit_ProbesWithOne()
    {
        var probe = SqlServerFeatureStore.BuildProbeQuery(new FeatureQuery { Limit = 0 });

        Assert.Equal(1, probe.Limit);
    }

    [UnitTest]
    public void BuildProbeQuery_MaxLimit_DoesNotOverflow()
    {
        var probe = SqlServerFeatureStore.BuildProbeQuery(new FeatureQuery { Limit = int.MaxValue });

        Assert.Equal(int.MaxValue, probe.Limit);
    }

    [UnitTest]
    public void TrimProbeResult_NegativeLimitWithEmptyResults_DoesNotCrashOnRemoveAt()
    {
        var result = SqlServerFeatureStore.TrimProbeResult(requestedLimit: -1, ImmutableArray<Feature>.Empty);

        Assert.False(result.HasMore);
        Assert.Empty(result.Features);
    }

    [UnitTest]
    public void TrimProbeResult_ZeroLimitWithProbeRow_ReportsHasMoreAndTrims()
    {
        var row = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty);

        var result = SqlServerFeatureStore.TrimProbeResult(requestedLimit: 0, [row]);

        Assert.True(result.HasMore);
        Assert.Empty(result.Features);
    }
}
