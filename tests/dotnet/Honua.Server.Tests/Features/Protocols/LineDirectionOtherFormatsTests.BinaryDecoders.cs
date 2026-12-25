// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Google.Protobuf;

namespace Honua.Server.Tests.Features.Protocols;

public sealed partial class LineDirectionOtherFormatsTests
{
    private readonly record struct PbfTransform(bool LowerLeft, double ScaleX, double ScaleY, double TranslateX, double TranslateY);

    private static List<(double X, double Y)[]> DecodeGeoServicesPbf(byte[] bytes)
    {
        var transform = new PbfTransform(false, 1.0, 1.0, 0.0, 0.0);
        var rawParts = new List<(uint[] Lengths, long[] Coords)>();

        using var root = new CodedInputStream(bytes);
        for (var tag = root.ReadTag(); tag != 0; tag = root.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(tag) != 2)
            {
                root.SkipLastField();
                continue;
            }

            ReadPbfQueryResult(root.ReadBytes(), ref transform, rawParts);
        }

        return DecodePbfParts(transform, rawParts);
    }

    private static void ReadPbfQueryResult(
        ByteString queryResultBytes,
        ref PbfTransform transform,
        List<(uint[] Lengths, long[] Coords)> rawParts)
    {
        using var queryResult = queryResultBytes.CreateCodedInput();
        for (var qTag = queryResult.ReadTag(); qTag != 0; qTag = queryResult.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(qTag) != 1)
            {
                queryResult.SkipLastField();
                continue;
            }

            using var featureResult = queryResult.ReadBytes().CreateCodedInput();
            for (var fTag = featureResult.ReadTag(); fTag != 0; fTag = featureResult.ReadTag())
            {
                switch (WireFormat.GetTagFieldNumber(fTag))
                {
                    case 12:
                        transform = ReadPbfTransform(featureResult.ReadBytes());
                        break;
                    case 15:
                        if (ReadFeatureGeometryMessage(featureResult.ReadBytes(), geometryFieldNumber: 2) is { } geometry)
                        {
                            rawParts.Add(geometry);
                        }
                        break;
                    default:
                        featureResult.SkipLastField();
                        break;
                }
            }
        }
    }

    private static List<(double X, double Y)[]> DecodePbfParts(
        PbfTransform transform,
        List<(uint[] Lengths, long[] Coords)> rawParts)
    {
        var parts = new List<(double X, double Y)[]>();
        foreach (var (lengths, coords) in rawParts)
        {
            var offset = 0;
            var partLengths = lengths.Length > 0 ? lengths : [(uint)(coords.Length / 2)];
            foreach (var length in partLengths)
            {
                long accX = 0, accY = 0;
                var part = new (double X, double Y)[length];
                for (var i = 0; i < length; i++)
                {
                    accX += coords[offset++];
                    accY += coords[offset++];
                    var x = transform.TranslateX + (accX * transform.ScaleX);
                    var y = transform.LowerLeft
                        ? transform.TranslateY + (accY * transform.ScaleY)
                        : transform.TranslateY - (accY * transform.ScaleY);
                    part[i] = (x, y);
                }

                parts.Add(part);
            }
        }

        return parts;
    }

    private static PbfTransform ReadPbfTransform(ByteString message)
    {
        var lowerLeft = false;
        double scaleX = 1.0, scaleY = 1.0, translateX = 0.0, translateY = 0.0;
        using var input = message.CreateCodedInput();
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1:
                    lowerLeft = input.ReadEnum() == 1;
                    break;
                case 2:
                    (scaleX, scaleY) = ReadXyDoubles(input.ReadBytes());
                    break;
                case 3:
                    (translateX, translateY) = ReadXyDoubles(input.ReadBytes());
                    break;
                default:
                    input.SkipLastField();
                    break;
            }
        }

        return new PbfTransform(lowerLeft, scaleX, scaleY, translateX, translateY);
    }

    private static (double X, double Y) ReadXyDoubles(ByteString message)
    {
        double x = 0.0, y = 0.0;
        using var input = message.CreateCodedInput();
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 1: x = input.ReadDouble(); break;
                case 2: y = input.ReadDouble(); break;
                default: input.SkipLastField(); break;
            }
        }

        return (x, y);
    }

    private static (uint[] Lengths, long[] Coords)? ReadFeatureGeometryMessage(ByteString message, int geometryFieldNumber)
    {
        using var feature = message.CreateCodedInput();
        for (var tag = feature.ReadTag(); tag != 0; tag = feature.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(tag) != geometryFieldNumber)
            {
                feature.SkipLastField();
                continue;
            }

            var lengths = new List<uint>();
            var coords = new List<long>();
            using var geometry = feature.ReadBytes().CreateCodedInput();
            for (var gTag = geometry.ReadTag(); gTag != 0; gTag = geometry.ReadTag())
            {
                switch (WireFormat.GetTagFieldNumber(gTag))
                {
                    case 2:
                        ReadPackedUInt32(geometry.ReadBytes(), lengths);
                        break;
                    case 3:
                        ReadPackedSInt64(geometry.ReadBytes(), coords);
                        break;
                    default:
                        geometry.SkipLastField();
                        break;
                }
            }

            return (lengths.ToArray(), coords.ToArray());
        }

        return null;
    }

    private static void ReadPackedUInt32(ByteString message, List<uint> destination)
    {
        using var packed = message.CreateCodedInput();
        while (!packed.IsAtEnd)
        {
            destination.Add(packed.ReadUInt32());
        }
    }

    private static void ReadPackedSInt64(ByteString message, List<long> destination)
    {
        using var packed = message.CreateCodedInput();
        while (!packed.IsAtEnd)
        {
            destination.Add(packed.ReadSInt64());
        }
    }

    private static List<(double X, double Y)[]> DecodeGeobuf(byte[] bytes)
    {
        var dimensions = 2;
        var precision = 6;
        ByteString? featureCollection = null;

        using var input = new CodedInputStream(bytes);
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            switch (WireFormat.GetTagFieldNumber(tag))
            {
                case 2: dimensions = (int)input.ReadUInt32(); break;
                case 3: precision = (int)input.ReadUInt32(); break;
                case 4: featureCollection = input.ReadBytes(); break;
                default: input.SkipLastField(); break;
            }
        }

        featureCollection.Should().NotBeNull();
        return DecodeGeobufFeatures(featureCollection!, dimensions, Math.Pow(10, precision));
    }

    private static List<(double X, double Y)[]> DecodeGeobufFeatures(ByteString featureCollection, int dimensions, double scale)
    {
        var parts = new List<(double X, double Y)[]>();
        using var collection = featureCollection.CreateCodedInput();
        for (var cTag = collection.ReadTag(); cTag != 0; cTag = collection.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(cTag) != 1)
            {
                collection.SkipLastField();
                continue;
            }

            var (lengths, coords) = ReadFeatureGeometryMessage(collection.ReadBytes(), geometryFieldNumber: 1) ?? ([], []);
            var offset = 0;
            var partLengths = lengths.Length > 0 ? lengths : [(uint)(coords.Length / dimensions)];
            foreach (var length in partLengths)
            {
                long accX = 0, accY = 0;
                var part = new (double X, double Y)[length];
                for (var i = 0; i < length; i++)
                {
                    accX += coords[offset];
                    accY += coords[offset + 1];
                    offset += dimensions;
                    part[i] = (accX / scale, accY / scale);
                }

                parts.Add(part);
            }
        }

        return parts;
    }

    private static List<(double X, double Y)[]> DecodeMvt(byte[] bytes)
    {
        var parts = new List<(double X, double Y)[]>();
        using var tile = new CodedInputStream(bytes);
        for (var tag = tile.ReadTag(); tag != 0; tag = tile.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(tag) != 3)
            {
                tile.SkipLastField();
                continue;
            }

            using var layer = tile.ReadBytes().CreateCodedInput();
            for (var lTag = layer.ReadTag(); lTag != 0; lTag = layer.ReadTag())
            {
                if (WireFormat.GetTagFieldNumber(lTag) != 2)
                {
                    layer.SkipLastField();
                    continue;
                }

                TraceMvtCommands(ReadMvtCommands(layer.ReadBytes()), parts);
            }
        }

        return parts;
    }

    private static List<uint> ReadMvtCommands(ByteString featureBytes)
    {
        var commands = new List<uint>();
        using var feature = featureBytes.CreateCodedInput();
        for (var tag = feature.ReadTag(); tag != 0; tag = feature.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(tag) != 4)
            {
                feature.SkipLastField();
                continue;
            }

            ReadPackedUInt32(feature.ReadBytes(), commands);
        }

        return commands;
    }

    private static void TraceMvtCommands(List<uint> commands, List<(double X, double Y)[]> parts)
    {
        long cursorX = 0, cursorY = 0;
        List<(double X, double Y)>? current = null;
        for (var i = 0; i < commands.Count;)
        {
            var header = commands[i++];
            var commandId = header & 0x7;
            var count = (int)(header >> 3);
            if (commandId == 1)
            {
                if (current is { Count: > 0 })
                {
                    parts.Add(current.ToArray());
                }

                current = [];
            }
            else if (commandId != 2 || current is null)
            {
                throw new InvalidOperationException($"Unexpected MVT command {commandId}.");
            }

            for (var j = 0; j < count; j++)
            {
                cursorX += ZigZagDecode(commands[i++]);
                cursorY += ZigZagDecode(commands[i++]);
                current.Add((cursorX, cursorY));
            }
        }

        if (current is { Count: > 0 })
        {
            parts.Add(current.ToArray());
        }
    }

    private static long ZigZagDecode(uint value) => (value >> 1) ^ -(long)(value & 1);
}
