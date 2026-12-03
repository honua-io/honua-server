// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FlatGeobuf;
using FlatGeobuf.Index;

namespace Honua.Core.Features.FileImport.Services;

// The FlatGeobuf library allocates the header and each feature from their size prefixes and stops quietly at
// the end of the stream. Walking the prefixes first rejects a size larger than the file before anything is
// allocated, and a file that ends inside a feature or holds fewer features than its header declares.
internal static class FlatGeobufStructure
{
    private const int MagicLength = 8;
    private const int SizePrefixLength = 4;
    private const int PreambleLength = MagicLength + SizePrefixLength;
    private const int CancellationCheckInterval = 4096;

    public static void Validate(Stream stream, CancellationToken cancellationToken)
    {
        var start = stream.Position;
        var header = ReadHeader(stream, start);
        var indexStart = start + PreambleLength + header.HeaderSize;
        var indexSize = IndexSize(header);
        if (indexSize > stream.Length - indexStart)
        {
            throw new InvalidDataException("The FlatGeobuf file is incomplete: it ends inside its spatial index.");
        }

        var present = CountFeatures(stream, indexStart + indexSize, cancellationToken);
        if (header.FeatureCount > 0 && present != header.FeatureCount)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf file is incomplete: its header declares {header.FeatureCount:N0} features but {present:N0} are present.");
        }

        stream.Position = start;
    }

    // Whether the declared header size fits in the stream, checked before a caller lets the library allocate it.
    public static bool HeaderFits(Stream stream)
    {
        var start = stream.Position;
        Span<byte> preamble = stackalloc byte[PreambleLength];
        var fits = stream.ReadAtLeast(preamble, PreambleLength, throwOnEndOfStream: false) == PreambleLength
            && BinaryPrimitives.ReadUInt32LittleEndian(preamble[MagicLength..]) <= stream.Length - start - PreambleLength;
        stream.Position = start;
        return fits;
    }

    private static DeclaredHeader ReadHeader(Stream stream, long start)
    {
        Span<byte> preamble = stackalloc byte[PreambleLength];
        if (stream.Length - start < PreambleLength || stream.ReadAtLeast(preamble, PreambleLength, throwOnEndOfStream: false) < PreambleLength)
        {
            throw new InvalidDataException("The FlatGeobuf file is incomplete: it is shorter than its header.");
        }

        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(preamble[MagicLength..]);
        if (headerSize > stream.Length - start - PreambleLength)
        {
            throw new InvalidDataException(
                $"The FlatGeobuf file is damaged or incomplete: its header declares {headerSize:N0} bytes but the file has {stream.Length - start:N0}.");
        }

        stream.Position = start;
        var header = Helpers.ReadHeader(stream);
        return new DeclaredHeader(headerSize, header.FeaturesCount, header.IndexNodeSize);
    }

    private static long IndexSize(DeclaredHeader header)
    {
        if (header.IndexNodeSize == 0 || header.FeatureCount == 0)
        {
            return 0;
        }

        return header.IndexNodeSize >= 2
            ? (long)Math.Min(PackedRTree.CalcSize(header.FeatureCount, header.IndexNodeSize), long.MaxValue)
            : throw new InvalidDataException("The FlatGeobuf header is damaged: its spatial index node size is invalid.");
    }

    private static ulong CountFeatures(Stream stream, long featuresStart, CancellationToken cancellationToken)
    {
        Span<byte> prefix = stackalloc byte[SizePrefixLength];
        var position = featuresStart;
        ulong count = 0;
        while (position < stream.Length)
        {
            if (count % CancellationCheckInterval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            stream.Position = position;
            var remaining = stream.Length - position - SizePrefixLength;
            if (remaining < 0 || stream.ReadAtLeast(prefix, SizePrefixLength, throwOnEndOfStream: false) < SizePrefixLength
                || BinaryPrimitives.ReadUInt32LittleEndian(prefix) > remaining)
            {
                throw new InvalidDataException(
                    $"The FlatGeobuf file is incomplete: feature {count + 1:N0} is cut off. The file may have been cut off during copy.");
            }

            position += SizePrefixLength + BinaryPrimitives.ReadUInt32LittleEndian(prefix);
            count++;
        }

        return count;
    }

    private readonly record struct DeclaredHeader(uint HeaderSize, ulong FeatureCount, ushort IndexNodeSize);
}
