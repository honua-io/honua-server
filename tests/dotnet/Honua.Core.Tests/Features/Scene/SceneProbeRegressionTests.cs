// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Scene.Generation;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene;

public sealed class SceneProbeRegressionTests
{
    [UnitTest]
    public void NormalizeToGlb_EmbeddedGltfWithDuplicateJsonKeys_ThrowsValidationException()
    {
        var gltf = Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[],"buffers":[]}""");

        var act = () => GltfModelNormalizer.NormalizeToGlb(
            gltf,
            "dup.gltf",
            generatorTag: null,
            CancellationToken.None);

        act.Should().Throw<ValidationException>();
    }

    [UnitTest]
    public void BuildPages_TinyPositiveGeometricError_ProducesFiniteLodThreshold()
    {
        var document = new TilesetDocument
        {
            Asset = new TilesetAsset { Version = "1.1" },
            GeometricError = 100.0,
            Root = new TileNode
            {
                BoundingVolume = new BoundingVolume
                {
                    Region = [-1.3197, 0.69886, -1.31966, 0.69890, 0.0, 40.0]
                },
                GeometricError = 100.0,
                Children =
                [
                    new TileNode
                    {
                        BoundingVolume = new BoundingVolume
                        {
                            Region = [-1.3197, 0.69886, -1.31966, 0.69890, 0.0, 40.0]
                        },
                        GeometricError = 1e-308,
                        Content = new TileContent { Uri = "tile.glb" }
                    }
                ]
            }
        };

        var pages = I3sNodePageProjector.BuildPages(document);

        var child = pages[0].Nodes[1];
        double.IsFinite(child.LodThreshold).Should().BeTrue();
        child.LodThreshold.Should().BeGreaterThan(0d);
    }
}
