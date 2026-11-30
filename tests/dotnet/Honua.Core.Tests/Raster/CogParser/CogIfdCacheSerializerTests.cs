// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Xunit;

namespace Honua.Core.Tests.Raster.CogParser;

public sealed class CogIfdCacheSerializerTests
{
    [Fact]
    public void SerializeAndTryDeserialize_ValidLevels_RoundTripsOffsetsByteCountsAndTables()
    {
        CogOverviewLevel[] levels =
        [
            new(0, 512, 512, 8, [128, 256, 384, 512], [100, 110, 120, 130], [0xFF, 0xD8, 0xFF, 0xD9], 2),
            new(1, 256, 256, 64, [700], [90], null, 1)
        ];

        var payload = CogIfdCacheSerializer.Serialize("etag-v1", 4096, levels);
        var ok = CogIfdCacheSerializer.TryDeserialize(payload, out var parsed);

        ok.Should().BeTrue();
        parsed.Should().NotBeNull();
        parsed!.ETag.Should().Be("etag-v1");
        parsed.ObjectSizeBytes.Should().Be(4096);
        var restored = CogIfdCacheSerializer.ToOverviewLevels(parsed);
        restored.Should().HaveCount(2);
        restored[0].TileOffsets.Should().Equal(128, 256, 384, 512);
        restored[0].TileByteCounts.Should().Equal(100, 110, 120, 130);
        restored[0].JpegTables.Should().Equal(0xFF, 0xD8, 0xFF, 0xD9);
        restored[0].Predictor.Should().Be(2);
        restored[1].TileOffsets.Should().Equal(700);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-json")]
    [InlineData("{\"version\":99,\"etag\":\"e\",\"objectSizeBytes\":10,\"overviewLevels\":[]}")]
    [InlineData("{\"version\":1,\"etag\":\"\",\"objectSizeBytes\":10,\"overviewLevels\":[{\"level\":0,\"width\":1,\"height\":1,\"ifdOffset\":8,\"tileOffsets\":[1],\"tileByteCounts\":[1]}]}")]
    [InlineData("{\"version\":1,\"etag\":\"e\",\"objectSizeBytes\":10,\"overviewLevels\":[{\"level\":0,\"width\":1,\"height\":1,\"ifdOffset\":8,\"tileOffsets\":[1,2],\"tileByteCounts\":[1]}]}")]
    public void TryDeserialize_MalformedOrInvalidPayloads_ReturnsFalse(string? raw)
    {
        var bytes = raw is null ? null : Encoding.UTF8.GetBytes(raw);

        var ok = CogIfdCacheSerializer.TryDeserialize(bytes, out var parsed);

        ok.Should().BeFalse();
        parsed.Should().BeNull();
    }
}
