// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FlatGeobuf;
using FlatGeobuf.NTS;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using Feature = NetTopologySuite.Features.Feature;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class FlatGeobufTruncationPreviewTests
{
    private const int FeatureCount = 1000;

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData(0.9)]
    [InlineData(0.5)]
    public async Task PreviewFileAsync_FileCutShort_FailsAsIncomplete(double keptFraction)
    {
        var bytes = Points();

        var failure = await PreviewFailureAsync(bytes[..(int)(bytes.Length * keptFraction)]);

        failure.WithMessage("*FlatGeobuf file is incomplete*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_LastThreeBytesMissing_FailsAsIncomplete()
    {
        var bytes = Points();

        (await PreviewFailureAsync(bytes[..^3])).WithMessage("*feature 1,000 is cut off*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_HeaderSizeLargerThanTheFile_FailsBeforeAllocating()
    {
        var bytes = Points();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 1024 * 1024 * 1024);

        (await PreviewFailureAsync(bytes)).WithMessage("*header declares 1,073,741,824 bytes*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task PreviewFileAsync_CompleteFile_PreviewsEveryFeature()
    {
        await using var stream = new MemoryStream(Points());

        var preview = await PreviewImportServiceFactory.Create().PreviewFileAsync(stream, "points.fgb");

        preview.TotalFeatureCount.Should().Be(FeatureCount);
    }

    private static byte[] Points()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var collection = new FeatureCollection();
        for (var i = 0; i < FeatureCount; i++)
        {
            collection.Add(new Feature(
                factory.CreatePoint(new Coordinate(-157.8 + (i * 0.001), 21.3)),
                new AttributesTable { { "name", $"point {i}" } }));
        }

        return FeatureCollectionConversions.Serialize(collection, GeometryType.Point);
    }

    private static async Task<FluentAssertions.Specialized.ExceptionAssertions<InvalidDataException>> PreviewFailureAsync(byte[] bytes)
    {
        await using var stream = new MemoryStream(bytes);
        var act = () => PreviewImportServiceFactory.Create().PreviewFileAsync(stream, "points.fgb");
        return await act.Should().ThrowAsync<InvalidDataException>();
    }
}
