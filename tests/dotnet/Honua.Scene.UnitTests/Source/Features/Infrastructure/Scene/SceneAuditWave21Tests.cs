// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Scene.UnitTests.Source.Features.Infrastructure.Scene;

public sealed class SceneAuditWave21Tests
{
    [UnitTheory]
    [InlineData(".")]
    [InlineData("   ")]
    [InlineData("bad\0id")]
    public void SceneTilesetStaging_ResolveOutputDirectory_UnsafeSegment_Throws(string segment)
    {
        var act = () => SceneTilesetStaging.ResolveOutputDirectory("/data", "scenes", segment);

        act.Should().Throw<InvalidOperationException>();
    }

    [UnitTheory]
    [InlineData("vt 0.1 0.2")]
    [InlineData("vn 0 1 0")]
    public void ObjToGlbConverter_Convert_ExcessiveTexCoordOrNormalLines_ThrowsValidationException(string repeatedLine)
    {
        var sb = new StringBuilder(500_005 * (repeatedLine.Length + 1));
        for (var i = 0; i < 500_001; i++)
        {
            sb.Append(repeatedLine).Append('\n');
        }

        var act = () => ObjToGlbConverter.Convert(Encoding.UTF8.GetBytes(sb.ToString()));

        act.Should().Throw<ValidationException>();
    }

    [UnitTest]
    public void GltfModelNormalizer_NormalizeToGlb_OversizedBase64Buffer_ThrowsValidationException()
    {
        var maxBytes = 64 * 1024 * 1024;
        var hugeBase64 = new string('A', 4 * ((maxBytes + 2) / 3) + 4);
        var gltf = $$"""
            {
              "asset": { "version": "2.0" },
              "buffers": [{ "uri": "data:application/octet-stream;base64,{{hugeBase64}}" }]
            }
            """;

        var act = () => GltfModelNormalizer.NormalizeToGlb(
            Encoding.UTF8.GetBytes(gltf), "oversized.gltf", null, CancellationToken.None);

        act.Should().Throw<ValidationException>();
    }

    [UnitTheory]
    [InlineData(double.NaN, 10.0)]
    [InlineData(0.0, double.PositiveInfinity)]
    [InlineData(500.0, 100.0)]
    public void I3sToTilesetConverter_Convert_InvalidVerticalExtent_Throws(double zmin, double zmax)
    {
        var layer = BuildLayer(zmin, zmax);

        var act = () => I3sToTilesetConverter.Convert(layer);

        act.Should().Throw<I3sConversionException>()
            .Which.Reason.Should().Be(I3sConversionErrorReason.MissingExtent);
    }

    [UnitTest]
    public void I3sToTilesetConverter_Convert_OnlyZminProvided_DoesNotInvertRegion()
    {
        var layer = BuildLayer(120.0, null);

        var tileset = I3sToTilesetConverter.Convert(layer);

        tileset.Root.BoundingVolume.Region![4].Should().Be(120.0);
        tileset.Root.BoundingVolume.Region![5].Should().Be(120.0);
    }

    [UnitTest]
    public void I3sGeometryTranscoder_Transcode_NonFiniteVertex_ThrowsArgumentException()
    {
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices =
                [
                    new SceneVertex(double.NaN, 37.8, 0),
                    new SceneVertex(-122.39, 37.8, 0),
                    new SceneVertex(-122.39, 37.81, 0),
                    new SceneVertex(double.NaN, 37.8, 0)
                ]
            }
        };

        var act = () => I3sGeometryTranscoder.Transcode([feature]);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public async Task SceneObjectOriginReader_OpenReadAsync_RangeLengthExceedingIntMax_ReturnsByteBudgetExceeded()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(CloudStorageProvider.Local);
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CloudFile
            {
                FileId = "scenes/overflow/tileset.json",
                FileName = "tileset.json",
                ContentType = "application/json",
                StoragePath = "scenes/overflow/tileset.json",
                Provider = CloudStorageProvider.Local,
                SizeBytes = 3L * 1024 * 1024 * 1024,
                UploadedAt = DateTimeOffset.UtcNow
            });
        var rangeReader = Substitute.For<ICloudRangeReader>();
        rangeReader.Provider.Returns(CloudStorageProvider.Local);

        var reader = new SceneObjectOriginReader(
            Options.Create(new SceneObjectOriginOptions { MaxRangeReadBytes = 4L * 1024 * 1024 * 1024 }),
            NullLogger<SceneObjectOriginReader>.Instance,
            storage,
            [rangeReader]);
        var scene = new SceneDataset
        {
            Id = "overflow-scene",
            Name = "Overflow",
            AssetRoot = "/nonexistent-root-for-test",
            AssetStoragePrefix = "scenes/overflow",
            TilesetFileName = "tileset.json"
        };

        var range = new SceneByteRange(0, (long)int.MaxValue + 100);
        var metadata = await reader.GetMetadataAsync(scene, "tileset.json", CancellationToken.None);
        using var result = await reader.OpenReadAsync(scene, metadata!, range, CancellationToken.None);

        result.Status.Should().Be(SceneObjectAssetReadStatus.ByteBudgetExceeded);
        await rangeReader.DidNotReceiveWithAnyArgs().ReadRangeStreamAsync(default!, default!, default, default, default!, default);
    }

    private static I3sSceneLayerDocument BuildLayer(double? zmin, double? zmax) => new()
    {
        Id = 0,
        LayerType = "3DObject",
        SpatialReference = new I3sSpatialReference { Wkid = 4326 },
        FullExtent = new I3sFullExtent
        {
            Xmin = -122.5,
            Ymin = 37.7,
            Xmax = -122.4,
            Ymax = 37.8,
            Zmin = zmin,
            Zmax = zmax,
            SpatialReference = new I3sSpatialReference { Wkid = 4326 }
        }
    };
}
