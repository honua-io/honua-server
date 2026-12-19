// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Import.FileImport;
using Honua.TestKit.Attributes;

namespace Honua.Import.UnitTests;

public sealed class TileCachePackageBoundsTests
{
    [UnitTest]
    public async Task CopyAsync_ExactLimit_ReturnsTotalBytes()
    {
        using var source = new MemoryStream(new byte[16]);
        using var destination = new MemoryStream();

        var written = await BoundedStreamCopy.CopyAsync(
            new BoundedStreamCopyRequest(source, destination, Limit: 16),
            CancellationToken.None);

        written.Should().Be(16);
        destination.Length.Should().Be(16);
    }

    [UnitTest]
    public async Task CopyAsync_OverLimit_StopsAndReturnsNull()
    {
        using var source = new MemoryStream(new byte[100]);
        using var destination = new MemoryStream();

        var written = await BoundedStreamCopy.CopyAsync(
            new BoundedStreamCopyRequest(source, destination, Limit: 16),
            CancellationToken.None);

        written.Should().BeNull();
        destination.Length.Should().BeLessThanOrEqualTo(16);
    }
}
