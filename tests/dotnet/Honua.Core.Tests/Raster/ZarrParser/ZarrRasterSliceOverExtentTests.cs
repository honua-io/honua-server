// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Core.Tests.Raster.ZarrParser;

public sealed class ZarrRasterSliceOverExtentTests
{
    [UnitTest]
    public async Task ReadAsync_OverExtentNativeBounds_PreservesRequestedExtentWithoutStretching()
    {
        var coverageExtent = new RasterExtent { XMin = 0d, YMin = 0d, XMax = 4d, YMax = 4d, Srid = 4326 };
        var requestedBounds = new RasterExtent { XMin = 0d, YMin = 0d, XMax = 8d, YMax = 8d, Srid = 4326 };
        var reader = CreateReader(coverageExtent);

        var result = await reader.ReadAsync(
            7,
            new ZarrRasterSliceReadRequest(
                requestedBounds,
                4326,
                8,
                8,
                [new ZarrPointSliceSelection("temp", "level", 100d)]));

        result.Status.Should().Be(ZarrRasterSliceReadStatus.Success, result.Error);
        result.Raster.Should().NotBeNull();
        result.Raster!.Value.Extent.Should().Be(requestedBounds);
        // Top-right pixel (x=7, y=0) lies outside [0,0,4,4] and must remain transparent.
        result.Rgba![(0 * 8 + 7) * 4 + 3].Should().Be(0);
        // Bottom-left pixel (x=0, y=7) lies inside [0,0,4,4] and must be opaque.
        result.Rgba[(7 * 8 + 0) * 4 + 3].Should().Be(255);
    }

    private static ZarrRasterSliceReader CreateReader(RasterExtent coverageExtent)
    {
        var registration = new ZarrRegistration
        {
            Id = 1,
            LayerId = 7,
            Name = "temp",
            Provider = CloudStorageProvider.Local,
            Bucket = "b",
            RootPath = "r",
            Metadata = CreateMetadata(coverageExtent),
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var zarrStore = Substitute.For<IZarrStore>();
        zarrStore.ListByLayerAsync(7, Arg.Any<CancellationToken>()).Returns([registration]);
        var chunk = new byte[4 * sizeof(float)];
        for (var i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(chunk.AsSpan(i * sizeof(float)), 10f + i);
        }

        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.Local);
        rangeReader.ReadRangeAsync("b", "r/temp/0.0.0", Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(chunk);
        return new ZarrRasterSliceReader(zarrStore, new ZarrSubsetReader(), [rangeReader]);
    }

    private static ZarrStoreMetadata CreateMetadata(RasterExtent coverageExtent)
    {
        var array = new ZarrArrayMetadata(
            "temp",
            ZarrFormatVersion.V2,
            "temp",
            [1, 2, 2],
            [1, 2, 2],
            "<f4",
            "C",
            null,
            null,
            ["level", "lat", "lon"],
            ZarrChunkKeyEncoding.V2);
        return new ZarrStoreMetadata(
            ZarrFormatVersion.V2,
            4326,
            coverageExtent,
            [array],
            PrimaryVariable: "temp",
            SpatialXDimension: "lon",
            SpatialYDimension: "lat",
            TemporalDimension: null,
            Axes: [new ZarrAxis("level", 1, [100d], 100d, 100d, "hPa")],
            YAxisAscending: true);
    }
}
