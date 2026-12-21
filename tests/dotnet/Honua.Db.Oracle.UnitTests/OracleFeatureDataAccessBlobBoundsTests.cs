// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Oracle.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Oracle.Tests;

[Trait("Tier", "Fast")]
public sealed class OracleFeatureDataAccessBlobBoundsTests
{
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
