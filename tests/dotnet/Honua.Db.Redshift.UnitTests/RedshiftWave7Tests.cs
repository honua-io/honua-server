// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Redshift.Features.FeatureStore;
using Honua.TestKit.Attributes;

namespace Honua.Db.Redshift.Tests;

[Trait("Tier", "Fast")]
public sealed class RedshiftWave7Tests
{
    [UnitTest]
    public void QueryAsync_NegativeLimitWithEmptyResults_DoesNotCrashOnRemoveAt()
    {
        var result = RedshiftFeatureStore.TrimProbeResult(requestedLimit: -1, ImmutableArray<Feature>.Empty);

        Assert.False(result.HasMore);
        Assert.Empty(result.Features);
    }
}
