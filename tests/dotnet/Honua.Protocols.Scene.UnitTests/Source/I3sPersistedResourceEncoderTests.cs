// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Text.Json;
using FluentAssertions;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.Scene.UnitTests.Source;

[Protocol(TestProtocols.Scene)]
public sealed class I3sPersistedResourceEncoderTests
{
    [UnitTest]
    public void BuildAttributes_NullableBool_UsesFloat64WithNanAndExcludesNullsFromStats()
    {
        SceneCachedFeature[] features =
        [
            new(1, new Dictionary<string, object?> { ["flag"] = true }),
            new(2, new Dictionary<string, object?> { ["flag"] = false }),
            new(3, new Dictionary<string, object?> { ["flag"] = null }),
        ];

        var attributes = I3sPersistedResourceEncoder.BuildAttributes(features);
        var flag = attributes.Single(a => a.Name == "flag");
        flag.AttributeValues!.ValueType.Should().Be("Float64");

        var mesh = BuildSimpleMesh(features);
        var encoded = I3sPersistedResourceEncoder.Encode(
            mesh, I3sPersistedResourceEncoder.Bounds(AllPositions(mesh)), attributes, CancellationToken.None);
        var buffer = encoded.Attributes[flag.Key!];

        BinaryPrimitives.ReadUInt32LittleEndian(buffer).Should().Be(3);
        BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(8)).Should().Be(1.0);
        BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(16)).Should().Be(0.0);
        double.IsNaN(BinaryPrimitives.ReadDoubleLittleEndian(buffer.AsSpan(24))).Should().BeTrue();

        var stats = I3sPersistedResourceEncoder.Statistics(features, attributes)[flag.Key!].Stats;
        stats.TotalValuesCount.Should().Be(2);
        stats.Count.Should().Be(2);
        stats.Min.Should().Be(0.0);
        stats.Max.Should().Be(1.0);
    }

    [UnitTest]
    public void BuildAttributes_NonNullableBool_KeepsUInt8Encoding()
    {
        SceneCachedFeature[] features =
        [
            new(1, new Dictionary<string, object?> { ["flag"] = true }),
            new(2, new Dictionary<string, object?> { ["flag"] = false }),
        ];

        var flag = I3sPersistedResourceEncoder.BuildAttributes(features).Single(a => a.Name == "flag");
        flag.AttributeValues!.ValueType.Should().Be("UInt8");
    }

    [UnitTest]
    public void BuildAttributes_LargeUnsignedObjectId_UsesOid64WithoutOverflow()
    {
        var largeId = (long)int.MaxValue + 500L;
        SceneCachedFeature[] features =
        [
            new(1, new Dictionary<string, object?>()),
            new(largeId, new Dictionary<string, object?>()),
        ];

        var attributes = I3sPersistedResourceEncoder.BuildAttributes(features);
        var oid = attributes.Single(a => a.Name == "OBJECTID");
        oid.AttributeValues!.ValueType.Should().Be("Oid64");
        I3sPersistedResourceEncoder.BuildFields(attributes).Single(f => f.Name == "OBJECTID").Type.Should().Be("esriFieldTypeOID");

        var mesh = BuildSimpleMesh(features);
        var encoded = I3sPersistedResourceEncoder.Encode(
            mesh, I3sPersistedResourceEncoder.Bounds(AllPositions(mesh)), attributes, CancellationToken.None);
        var buffer = encoded.Attributes[oid.Key!];

        BinaryPrimitives.ReadUInt32LittleEndian(buffer).Should().Be(2);
        BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8)).Should().Be(1UL);
        BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(16)).Should().Be((ulong)largeId);
    }

    [UnitTest]
    public void BuildAttributes_NegativeObjectId_ThrowsInvalidDataException()
    {
        SceneCachedFeature[] features = [new(-1, new Dictionary<string, object?>())];

        var act = () => I3sPersistedResourceEncoder.BuildAttributes(features);

        act.Should().Throw<InvalidDataException>().WithMessage("*non-negative*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(-179.9, 179.9, 0.2)]
    [InlineData(179.9, -179.9, -0.2)]
    [InlineData(10.0, 10.5, -0.5)]
    public void UnwrapLongitudeDelta_CrossesAntimeridian_ReturnsShortestSignedDelta(
        double longitude, double center, double expected)
        => I3sPersistedResourceEncoder.UnwrapLongitudeDelta(longitude, center).Should().BeApproximately(expected, 1e-9);

    [UnitTest]
    public void Statistics_NonFiniteFloat64Values_ExcludedFromCountsAndExtrema()
    {
        SceneCachedFeature[] features =
        [
            new(1, new Dictionary<string, object?> { ["h"] = double.NaN }),
            new(2, new Dictionary<string, object?> { ["h"] = double.PositiveInfinity }),
            new(3, new Dictionary<string, object?> { ["h"] = 12.5 }),
        ];

        var attributes = I3sPersistedResourceEncoder.BuildAttributes(features);
        var field = attributes.Single(a => a.Name == "h");
        var stats = I3sPersistedResourceEncoder.Statistics(features, attributes)[field.Key!].Stats;

        stats.TotalValuesCount.Should().Be(1);
        stats.Count.Should().Be(1);
        stats.Min.Should().Be(12.5);
        stats.Max.Should().Be(12.5);
    }

    [UnitTest]
    public void MergeCompatibleTextures_RequiresIdenticalKeySetAndBindingsAcrossAllMeshes()
    {
        var texA = new SceneTextureBinding(new([1, 2, 3], "image/png", "png"), TexCoord: 0, Factor: null);
        var texADifferent = new SceneTextureBinding(new([1, 2, 4], "image/png", "png"), TexCoord: 0, Factor: null);
        var texB = new SceneTextureBinding(new([9, 8, 7], "image/png", "png"), TexCoord: 0, Factor: null);

        var meshWithA = BuildSimpleMesh([new(1, new Dictionary<string, object?>())]) with
        {
            Textures = new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal) { ["0"] = texA },
        };
        var meshWithASame = BuildSimpleMesh([new(2, new Dictionary<string, object?>())]) with
        {
            Textures = new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal) { ["0"] = texA },
        };
        var meshUntextured = BuildSimpleMesh([new(3, new Dictionary<string, object?>())]);
        var meshWithB = BuildSimpleMesh([new(4, new Dictionary<string, object?>())]) with
        {
            Textures = new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal) { ["2"] = texB },
        };
        var meshWithADiff = BuildSimpleMesh([new(5, new Dictionary<string, object?>())]) with
        {
            Textures = new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal) { ["0"] = texADifferent },
        };

        HostedI3sSceneResourceProvider.MergeCompatibleTextures([meshWithA, meshWithASame]).Should().ContainKey("0");
        HostedI3sSceneResourceProvider.MergeCompatibleTextures([meshUntextured, meshWithA]).Should().BeEmpty();
        HostedI3sSceneResourceProvider.MergeCompatibleTextures([meshWithA, meshWithB]).Should().BeEmpty();
        HostedI3sSceneResourceProvider.MergeCompatibleTextures([meshWithA, meshWithADiff]).Should().BeEmpty();
    }

    private static SceneDecodedMesh BuildSimpleMesh(IReadOnlyList<SceneCachedFeature> features)
    {
        var triangles = features.Select((_, index) =>
        {
            var offset = index * 10.0;
            var a = new SceneMeshVertex(new(6378137 + offset, 0, 0), 0, 0, 0, 0, 1, 1, 1, 1, null);
            var b = new SceneMeshVertex(new(6378137 + offset, 10, 0), 1, 0, 0, 0, 1, 1, 1, 1, null);
            var c = new SceneMeshVertex(new(6378137 + offset, 0, 10), 0, 1, 0, 0, 1, 1, 1, 1, null);
            return new SceneMeshTriangle(index, a, b, c, new(1, 0, 0), 0);
        }).ToArray();

        return new SceneDecodedMesh(
            triangles,
            features,
            default(JsonElement),
            new Dictionary<string, SceneTextureBinding>(StringComparer.Ordinal));
    }

    private static IEnumerable<SceneCartesian> AllPositions(SceneDecodedMesh mesh)
        => mesh.Triangles.SelectMany(t => new[] { t.A.Position, t.B.Position, t.C.Position });
}
