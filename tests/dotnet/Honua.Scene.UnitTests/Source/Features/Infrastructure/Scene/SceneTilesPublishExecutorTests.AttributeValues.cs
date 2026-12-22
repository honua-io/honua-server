// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

// Attribute values read back from a tile are the values the layer holds, and a missing value stays missing.
public sealed partial class SceneTilesPublishExecutorTests
{
    [UnitTest]
    public async Task Execute_DoubleField_KeepsFullPrecision()
    {
        const double parcelArea = 1234567890.123456;

        var mesh = await GenerateMeshAsync(MetadataV2FieldType.Double, parcelArea, 0.1);

        mesh.Features.Select(feature => feature.Attributes["reading"]).Should().Equal(parcelArea, 0.1);
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData(MetadataV2FieldType.Integer)]
    [InlineData(MetadataV2FieldType.BigInteger)]
    [InlineData(MetadataV2FieldType.Float)]
    [InlineData(MetadataV2FieldType.Double)]
    public async Task Execute_MissingNumber_IsNotReadAsZero(MetadataV2FieldType fieldType)
    {
        var mesh = await GenerateMeshAsync(fieldType, null, 0);

        mesh.Features[0].Attributes["reading"].Should().BeNull();
        Convert.ToDouble(mesh.Features[1].Attributes["reading"], CultureInfo.InvariantCulture).Should().Be(0);
    }

    [UnitTest]
    public async Task Encode_IntegerFieldWithAMissingValue_WritesNotANumberToTheI3sBuffer()
    {
        var mesh = await GenerateMeshAsync(MetadataV2FieldType.Integer, null, 12);

        var (type, buffer) = EncodeReading(mesh);

        type.Should().Be("Float64");
        BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(8)).Should().Be(double.NaN);
        BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(16)).Should().Be(12);
    }

    [UnitTest]
    public async Task Encode_LargeIntegerFieldWithAMissingValue_KeepsEveryDigitAsText()
    {
        var mesh = await GenerateMeshAsync(MetadataV2FieldType.BigInteger, null, 9007199254740993L);

        var (type, buffer) = EncodeReading(mesh);

        type.Should().Be("String");
        BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8)).Should().Be(0);
        System.Text.Encoding.UTF8.GetString(buffer.AsSpan(16)).Should().Be("9007199254740993\0");
    }

    private async Task<SceneDecodedMesh> GenerateMeshAsync(MetadataV2FieldType fieldType, params object?[] readings)
    {
        _metadataProvider.SetGraph(BuildSceneGraph(fields:
        [
            new MetadataV2Field { Name = "reading", Type = fieldType, Nullable = true }
        ]));
        _featureSource.Features = SamplePolygons()
            .Zip(readings, static (feature, reading) => feature with
            {
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["reading"] = reading }
            })
            .ToList();

        var outcome = await _executor.RunDirectAsync(BuildIntent(), CancellationToken.None);
        return SceneGlbAssetReader.Read(
            await ReadFirstTileAsync(outcome.Result.AssetRoot),
            [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
            "Y",
            static _ => throw new InvalidOperationException("The tile is self-contained."),
            CancellationToken.None).Single();
    }

    private static (string? Type, byte[] Buffer) EncodeReading(SceneDecodedMesh mesh)
    {
        var attributes = I3sPersistedResourceEncoder.BuildAttributes(mesh.Features);
        var positions = mesh.Triangles.Select(static triangle => triangle.A.Position).ToArray();
        var encoded = I3sPersistedResourceEncoder.Encode(
            mesh, I3sPersistedResourceEncoder.Bounds(positions), attributes, CancellationToken.None);
        var reading = attributes.Single(static attribute => attribute.Name == "reading");
        return (reading.AttributeValues!.ValueType, encoded.Attributes[reading.Key!]);
    }
}
