// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Import.TileCachePackage;
using Honua.TestKit.Attributes;

namespace Honua.Import.UnitTests;

public sealed class TileCachePackageBoundsTests
{
    [UnitTest]
    public async Task CopyBoundedAsync_ExactLimit_SucceedsWithoutReportingOverflow()
    {
        using var source = new MemoryStream(new byte[16]);
        using var destination = new MemoryStream();

        var result = await TileCachePackageEndpoints.CopyBoundedAsync(
            source, destination, limit: 16, CancellationToken.None);

        result.ExceededLimit.Should().BeFalse();
        result.BytesWritten.Should().Be(16);
        destination.Length.Should().Be(16);
    }

    [UnitTest]
    public async Task CopyBoundedAsync_OverLimit_StopsAndReportsOverflow()
    {
        using var source = new MemoryStream(new byte[100]);
        using var destination = new MemoryStream();

        var result = await TileCachePackageEndpoints.CopyBoundedAsync(
            source, destination, limit: 16, CancellationToken.None);

        result.ExceededLimit.Should().BeTrue();
        destination.Length.Should().BeLessThanOrEqualTo(16);
    }
}
