// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.CogParser;
using Xunit;

namespace Honua.Core.Tests.Raster.CogParser;

public sealed partial class CogMetadataBoundsTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_OversizedModelPixelScaleCount_RejectsWithoutRemoteRead()
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 256)),
            Tag(257, 4, (1, 256)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
            Tag(33550, 12, (16_777_216, 100_000)),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "oversized-scale.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*ModelPixelScaleTag*");
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_OversizedModelTiepointCount_RejectsWithoutRemoteRead()
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 256)),
            Tag(257, 4, (1, 256)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
            Tag(33922, 12, (16_777_216, 100_000)),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "oversized-tiepoint.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*ModelTiepointTag*");
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_MultiGcpTiepointWithinBound_ReadsOnlySingleTiepointPrefix()
    {
        const uint tiepointOffset = 70_000;
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 256)),
            Tag(257, 4, (1, 256)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
            Tag(33922, 12, (24, tiepointOffset)),
        ]);
        var payload = new byte[tiepointOffset + (24 * sizeof(double))];
        Buffer.BlockCopy(tiff, 0, payload, 0, tiff.Length);
        var (reader, probe) = CreateTrackingReader(payload);

        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "gcps.tif");

        metadata.Width.Should().Be(256);
        probe.RemoteRequests.Should().ContainSingle(request => request.Offset == tiepointOffset && request.Length == 48);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_OversizedGeoKeyDirectoryCount_RejectsWithoutRemoteRead()
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 256)),
            Tag(257, 4, (1, 256)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
            Tag(34735, 3, (16_777_216, 100_000)),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "oversized-geokeys.tif");

        await act.Should().ThrowAsync<InvalidDataException>();
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_NonShortGeoKeyDirectoryType_RejectsWithoutRemoteRead()
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 256)),
            Tag(257, 4, (1, 256)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
            Tag(34735, 12, (16, 100_000)),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "bad-geokey-type.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*GeoKeyDirectoryTag*");
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(258)]
    [InlineData(339)]
    public async Task ReadMetadataAsync_OversizedBandArrayTag_RejectsWithoutRemoteRead(ushort tag)
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 256)),
            Tag(257, 4, (1, 256)),
            Tag(tag, 3, (16_777_216, 100_000)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "oversized-bands.tif");

        await act.Should().ThrowAsync<InvalidDataException>();
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(16_777_216u, 1u)]
    [InlineData(1u, 16_777_216u)]
    [InlineData(5u, 5u)]
    public async Task ReadMetadataAsync_TileIndexExceedingIfdTileCount_RejectsWithoutRemoteRead(
        uint offsetsCount,
        uint byteCountsCount)
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 512)),
            Tag(257, 4, (1, 512)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (offsetsCount, 100_000)),
            Tag(325, 4, (byteCountsCount, 200_000)),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "excess-tiles.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*tile index*");
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_MaskIfdTileIndexExceedingMaskTiles_RejectsWithoutRemoteRead()
    {
        const uint firstIfd = 8;
        const uint ifdSize = 2 + (8 * 12) + 4;
        var tiff = BuildMultiIfdClassicTiff(
        [
            (firstIfd, firstIfd + ifdSize,
            [
                Tag(254, 4, (1, 0)),
                Tag(256, 4, (1, 256)),
                Tag(257, 4, (1, 256)),
                Tag(259, 3, (1, 1)),
                Tag(322, 4, (1, 256)),
                Tag(323, 4, (1, 256)),
                Tag(324, 4, (1, 5000)),
                Tag(325, 4, (1, 1000)),
            ]),
            (firstIfd + ifdSize, 0u,
            [
                Tag(254, 4, (1, 4)),
                Tag(256, 4, (1, 256)),
                Tag(257, 4, (1, 256)),
                Tag(259, 3, (1, 1)),
                Tag(322, 4, (1, 256)),
                Tag(323, 4, (1, 256)),
                Tag(324, 4, (10_000, 100_000)),
                Tag(325, 4, (10_000, 200_000)),
            ]),
        ]);
        var (reader, probe) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "excess-mask-tiles.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*tile index*");
        probe.ReadCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_CumulativeTileIndexAcrossIfdsExceedsBudget_RejectsBeforeExceedingBudget()
    {
        const uint firstIfd = 8;
        const uint ifdSize = 2 + (7 * 12) + 4;
        const uint dimension = 640 * 256;
        const uint tileCount = 640 * 640;
        var tiff = BuildMultiIfdClassicTiff(
        [
            (firstIfd, firstIfd + ifdSize, BuildHugeTileIndexTags(new HugeTileIndexSpec { Dimension = dimension, TileCount = tileCount, OffsetsAt = 100_000, CountsAt = 2_000_000 })),
            (firstIfd + ifdSize, firstIfd + (2 * ifdSize), BuildHugeTileIndexTags(new HugeTileIndexSpec { Dimension = dimension, TileCount = tileCount, OffsetsAt = 4_000_000, CountsAt = 6_000_000 })),
            (firstIfd + (2 * ifdSize), 0u, BuildHugeTileIndexTags(new HugeTileIndexSpec { Dimension = dimension, TileCount = tileCount, OffsetsAt = 8_000_000, CountsAt = 10_000_000 })),
        ]);
        var (reader, probe) = CreateSyntheticZeroTailReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "cumulative-tiles.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*maximum allowed total*");
        probe.TotalBytesRequested.Should().BeLessThanOrEqualTo(16 * 1024 * 1024);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_CumulativeRemoteReadBudgetExceededAcrossIfds_RejectsWithinBudget()
    {
        var (reader, probe) = CreateOversizedIfdChainReader(ifdCount: 15, entriesPerIfd: 65_535);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "read-budget.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*budget*");
        probe.TotalBytesRequested.Should().BeLessThanOrEqualTo(16 * 1024 * 1024);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_PlanarConfigurationSeparate_AllowsPerBandTileCountAndRejectsExcess()
    {
        var validTiff = BuildPlanarCog(tileCount: 12);
        var (validReader, _) = CreateTrackingReader(validTiff);
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(validReader, "bucket", "planar-valid.tif");
        metadata.OverviewLevels[0].TileOffsets.Should().HaveCount(12);

        var invalidTiff = BuildPlanarCog(tileCount: 13);
        var (invalidReader, _) = CreateTrackingReader(invalidTiff);
        var act = () => new CogMetadataExtractor().ReadMetadataAsync(invalidReader, "bucket", "planar-excess.tif");
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*tile index*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadMetadataAsync_DimensionOverflowingInt32_RejectsWithInvalidDataException()
    {
        var tiff = BuildSingleIfdClassicTiff(
        [
            Tag(256, 4, (1, 0x8000_0000u)),
            Tag(257, 4, (1, 256)),
            Tag(259, 3, (1, 1)),
            Tag(322, 4, (1, 256)),
            Tag(323, 4, (1, 256)),
            Tag(324, 4, (1, 5000)),
            Tag(325, 4, (1, 1000)),
        ]);
        var (reader, _) = CreateTrackingReader(tiff);

        var act = () => new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", "overflow-dim.tif");

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*image dimensions*");
    }
}
