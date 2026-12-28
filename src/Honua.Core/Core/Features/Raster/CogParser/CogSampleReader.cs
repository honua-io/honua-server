// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Features.Raster.CogParser;

public static class CogSampleReader
{
    // Not a number when the buffer ends before the sample.
    public static double Read(byte[] buffer, int offset, CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(metadata);
        var size = metadata.BitsPerSample / 8;
        if (size <= 0 || offset < 0 || offset > buffer.Length - size)
        {
            return double.NaN;
        }

        var span = buffer.AsSpan(offset, size);
        return (metadata.PixelType, metadata.BitsPerSample) switch
        {
            ("int8", 8) => (sbyte)span[0],
            ("uint8", 8) => span[0],
            ("int16", 16) => metadata.IsLittleEndian ? BinaryPrimitives.ReadInt16LittleEndian(span) : BinaryPrimitives.ReadInt16BigEndian(span),
            ("uint16", 16) => metadata.IsLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span),
            ("int32", 32) => metadata.IsLittleEndian ? BinaryPrimitives.ReadInt32LittleEndian(span) : BinaryPrimitives.ReadInt32BigEndian(span),
            ("uint32", 32) => metadata.IsLittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span),
            ("float32", 32) => metadata.IsLittleEndian ? BinaryPrimitives.ReadSingleLittleEndian(span) : BinaryPrimitives.ReadSingleBigEndian(span),
            ("float64", 64) => metadata.IsLittleEndian ? BinaryPrimitives.ReadDoubleLittleEndian(span) : BinaryPrimitives.ReadDoubleBigEndian(span),
            _ => double.NaN,
        };
    }

    public static RasterSampleType SampleType(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return (metadata.PixelType, metadata.BitsPerSample) switch
        {
            ("int8", _) => RasterSampleType.Signed8,
            ("int16", _) => RasterSampleType.Signed16,
            ("uint16", _) => RasterSampleType.Unsigned16,
            ("int32", _) => RasterSampleType.Signed32,
            ("uint32", _) => RasterSampleType.Unsigned32,
            ("float32", _) => RasterSampleType.Floating32,
            ("float64", _) => RasterSampleType.Floating64,
            (_, 16) => RasterSampleType.Unsigned16,
            (_, 32) => RasterSampleType.Floating32,
            (_, 64) => RasterSampleType.Floating64,
            _ => RasterSampleType.Unsigned8,
        };
    }
}
