// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.IO;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.IO;

[Trait("Tier", "Fast")]
public sealed class BoundedStreamReaderTests
{
    [UnitTest]
    public void ReadToArray_StreamLongerThanLimit_Throws()
    {
        using var stream = new MemoryStream(new byte[32]);

        Assert.Throws<InvalidOperationException>(() => BoundedStreamReader.ReadToArray(stream, maxBytes: 16));
    }

    [UnitTest]
    public void ReadToArray_StreamWithinLimit_ReturnsAllBytes()
    {
        var payload = new byte[] { 10, 20, 30 };
        using var stream = new MemoryStream(payload);

        Assert.Equal(payload, BoundedStreamReader.ReadToArray(stream, maxBytes: 16));
    }
}
