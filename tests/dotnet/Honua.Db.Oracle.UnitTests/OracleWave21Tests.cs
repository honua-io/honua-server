// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Oracle.Features.FeatureStore;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Oracle.Tests;

[Trait("Tier", "Fast")]
public sealed class OracleWave21Tests
{
    [UnitTest]
    public void BuildProbeQuery_NegativeLimit_DoesNotIncrementLimit()
    {
        var probe = OracleFeatureStore.BuildProbeQuery(new FeatureQuery { Limit = -1 });

        Assert.Equal(-1, probe.Limit);
    }

    [UnitTest]
    public void BuildProbeQuery_ZeroLimit_ProbesWithOne()
    {
        var probe = OracleFeatureStore.BuildProbeQuery(new FeatureQuery { Limit = 0 });

        Assert.Equal(1, probe.Limit);
    }

    [UnitTest]
    public void BuildProbeQuery_MaxLimit_DoesNotOverflow()
    {
        var probe = OracleFeatureStore.BuildProbeQuery(new FeatureQuery { Limit = int.MaxValue });

        Assert.Equal(int.MaxValue, probe.Limit);
    }

    [UnitTest]
    public void TrimProbeResult_NegativeLimitWithEmptyResults_DoesNotCrashOnRemoveAt()
    {
        var result = OracleFeatureStore.TrimProbeResult(requestedLimit: -1, ImmutableArray<Feature>.Empty);

        Assert.False(result.HasMore);
        Assert.Empty(result.Features);
    }

    [UnitTest]
    public void ReadBoundedBytes_LengthExceedsMax_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OracleFeatureDataAccess.ReadBoundedBytes(static (_, _, _) => 0, length: 32, maxBytes: 16));
    }

    [UnitTest]
    public void ReadBoundedBytes_NegativeLength_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            OracleFeatureDataAccess.ReadBoundedBytes(static (_, _, _) => 0, length: -1, maxBytes: 16));
    }

    [UnitTest]
    public void ReadBoundedBytes_WithinLimit_CopiesBytes()
    {
        var source = new byte[] { 1, 2, 3, 4 };
        var copied = 0;

        var result = OracleFeatureDataAccess.ReadBoundedBytes((buffer, offset, count) =>
        {
            var remaining = source.Length - copied;
            if (remaining <= 0)
            {
                return 0;
            }
            var toCopy = Math.Min(remaining, count);
            Array.Copy(source, copied, buffer, offset, toCopy);
            copied += toCopy;
            return toCopy;
        }, source.Length, maxBytes: 16);

        Assert.Equal(source, result);
    }
}
