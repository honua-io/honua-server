// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Domain = Honua.Core.Features.Scene.Domain;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class SceneTileCatalogTests
{
    private static Domain.TilesetDocument BuildTwoLevelTileset()
    {
        return new Domain.TilesetDocument
        {
            GeometricError = 100,
            Root = new Domain.TileNode
            {
                GeometricError = 100,
                BoundingVolume = new Domain.BoundingVolume { Region = [-1.31, 0.69, -1.30, 0.70, 0, 20] },
                Content = new Domain.TileContent { Uri = "tiles/0.b3dm" },
                Children =
                [
                    new Domain.TileNode
                    {
                        GeometricError = 0,
                        BoundingVolume = new Domain.BoundingVolume { Region = [-1.31, 0.69, -1.30, 0.70, 0, 20] },
                        Content = new Domain.TileContent { Uri = "nested/sub.json" },
                    },
                ],
            },
        };
    }

    [UnitTest]
    public void Build_AssignsDeterministicIdsAndLods()
    {
        var entries = SceneTileCatalog.Build(BuildTwoLevelTileset());

        entries.Should().HaveCount(2);
        entries[0].NodeId.Should().Be("0");
        entries[0].Lod.Should().Be(0);
        entries[0].ChildIds.Should().ContainSingle().Which.Should().Be("0-0");
        entries[1].NodeId.Should().Be("0-0");
        entries[1].Lod.Should().Be(1);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("nested", "../tiles/0.b3dm", "tiles/0.b3dm")]
    [InlineData("a/b", "./../c/0.b3dm", "a/c/0.b3dm")]
    [InlineData("nested", "tiles/0.b3dm", "nested/tiles/0.b3dm")]
    [InlineData("", "./tiles/0.b3dm", "tiles/0.b3dm")]
    [InlineData("nested", "../../secret.b3dm", "../secret.b3dm")]
    public void ResolveRelativeUri_FromANestedTileset_CollapsesParentSegmentsInsideTheSceneOnly(
        string baseDirectory, string uri, string expected)
        => SceneTileCatalog.ResolveRelativeUri(baseDirectory, uri).Should().Be(expected);

    [UnitTest]
    public void ToProtoNode_CarriesChildIdsAndGeometricError()
    {
        var entries = SceneTileCatalog.Build(BuildTwoLevelTileset());

        var rootNode = SceneTileCatalog.ToProtoNode(entries[0]);

        rootNode.NodeId.Should().Be("0");
        rootNode.GeometricError.Should().Be(100);
        rootNode.ChildNodeIds.Should().ContainSingle().Which.Should().Be("0-0");
        rootNode.BoundingVolume.Should().NotBeNull();
    }

    [UnitTest]
    public void ToBoundingVolume_Region_KeepsRadiansAsTheContractRequires()
    {
        var volume = SceneTileCatalog.ToBoundingVolume(new Domain.BoundingVolume { Region = [-2.1, 0.6, -2.0, 0.7, 5, 25] });

        volume.Should().NotBeNull();
        volume!.Region.Extent.Xmin.Should().Be(-2.1);
        volume.Region.Extent.Ymin.Should().Be(0.6);
        volume.Region.Extent.Xmax.Should().Be(-2.0);
        volume.Region.Extent.Ymax.Should().Be(0.7);
        volume.Region.MinHeight.Should().Be(5);
        volume.Region.MaxHeight.Should().Be(25);
    }

    [UnitTest]
    public void ToBoundingVolume_NullVolume_ReturnsNull()
    {
        // The domain model only carries a region (no box/sphere), so a node with
        // no bounding volume must advertise none rather than a degenerate region.
        SceneTileCatalog.ToBoundingVolume(volume: null).Should().BeNull();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0)] // empty region
    [InlineData(4)] // horizontal-only, missing min/max height
    [InlineData(5)] // one element short of a full region
    [Trait("Category", "Unit")]
    public void ToBoundingVolume_InvalidRegion_ReturnsNullNotDegenerateRegion(int length)
    {
        // A region shorter than the required 6 elements (west/south/east/north/
        // minHeight/maxHeight) must map to null, never an all-zero region at the
        // equator/prime-meridian origin.
        var volume = new Domain.BoundingVolume { Region = new double[length] };

        SceneTileCatalog.ToBoundingVolume(volume).Should().BeNull();
    }

    private static Domain.TileNode ParseNode(string json)
        => JsonSerializer.Deserialize(json, Domain.TilesetJsonContext.Default.TileNode)!;

    [UnitTest]
    public void ToBoundingVolume_BoxOnlyNode_MapsToBoxVariant()
    {
        var node = ParseNode("""{"boundingVolume":{"box":[1,2,3,10,0,0,0,20,0,0,0,30]},"geometricError":1}""");

        var volume = SceneTileCatalog.ToBoundingVolume(node.BoundingVolume);

        volume.Should().NotBeNull();
        volume!.VolumeCase.Should().Be(Proto.BoundingVolume.VolumeOneofCase.Box);
        volume.Box.Components.Should().Equal(1, 2, 3, 10, 0, 0, 0, 20, 0, 0, 0, 30);
    }

    [UnitTest]
    public void ToBoundingVolume_SphereOnlyNode_MapsToSphereVariant()
    {
        var node = ParseNode("""{"boundingVolume":{"sphere":[1,2,3,40]},"geometricError":1}""");

        var volume = SceneTileCatalog.ToBoundingVolume(node.BoundingVolume);

        volume.Should().NotBeNull();
        volume!.VolumeCase.Should().Be(Proto.BoundingVolume.VolumeOneofCase.Sphere);
        volume.Sphere.CenterX.Should().Be(1);
        volume.Sphere.CenterY.Should().Be(2);
        volume.Sphere.CenterZ.Should().Be(3);
        volume.Sphere.Radius.Should().Be(40);
    }

    [UnitTest]
    public void IntersectsExtent_BoxOnlyNode_IsKeptUnderAnyFilter()
    {
        var node = ParseNode("""{"boundingVolume":{"box":[1,2,3,10,0,0,0,20,0,0,0,30]},"geometricError":1}""");
        var filter = new Proto.Extent3D { Extent = new Proto.Extent { Xmin = 100, Ymin = 10, Xmax = 110, Ymax = 20 } };

        SceneTileCatalog.IntersectsExtent(node, filter).Should().BeTrue();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("tiles/0.b3dm", Proto.TileContentType.B3Dm)]
    [InlineData("model.glb", Proto.TileContentType.Glb)]
    [InlineData("instanced.i3dm", Proto.TileContentType.I3Dm)]
    [InlineData("cloud.pnts", Proto.TileContentType.Pnts)]
    [InlineData("nested/sub.json", Proto.TileContentType.Unspecified)]
    [InlineData("", Proto.TileContentType.Unspecified)]
    [Trait("Category", "Unit")]
    public void ContentTypeFromUri_MapsByExtension(string uri, Proto.TileContentType expected)
    {
        SceneTileCatalog.ContentTypeFromUri(uri).Should().Be(expected);
    }

    [UnitTest]
    public void IntersectsExtent_WithNoFilter_ReturnsTrue()
    {
        var node = new Domain.TileNode { BoundingVolume = new Domain.BoundingVolume { Region = [0, 0, 0.1, 0.1, 0, 10] } };

        SceneTileCatalog.IntersectsExtent(node, requestExtent: null).Should().BeTrue();
    }

    [UnitTest]
    public void IntersectsExtent_WithDisjointFilter_ReturnsFalse()
    {
        // Node region spans ~0..5.7 degrees (0..0.1 rad); filter sits far east.
        var node = new Domain.TileNode { BoundingVolume = new Domain.BoundingVolume { Region = [0, 0, 0.1, 0.1, 0, 10] } };
        var filter = new Proto.Extent3D { Extent = new Proto.Extent { Xmin = 100, Ymin = 100, Xmax = 110, Ymax = 110 } };

        SceneTileCatalog.IntersectsExtent(node, filter).Should().BeFalse();
    }

    [UnitTest]
    public void IntersectsExtent_WithOverlappingFilter_ReturnsTrue()
    {
        // Node region spans ~0..5.7 degrees (0..0.1 rad); a filter overlapping
        // that footprint must include the node (positive filter outcome).
        var node = new Domain.TileNode { BoundingVolume = new Domain.BoundingVolume { Region = [0, 0, 0.1, 0.1, 0, 10] } };
        var filter = new Proto.Extent3D { Extent = new Proto.Extent { Xmin = 1, Ymin = 1, Xmax = 4, Ymax = 4 } };

        SceneTileCatalog.IntersectsExtent(node, filter).Should().BeTrue();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0)] // region entirely absent
    [InlineData(3)] // shorter than the 4 horizontal elements TryDecodeRegion needs
    [Trait("Category", "Unit")]
    public void IntersectsExtent_NodeWithoutDecodableRegion_WithFilter_ReturnsTrue(int regionLength)
    {
        // A node whose footprint cannot be decoded (missing/short region) must
        // never be silently dropped from a filtered stream — the include-on-
        // unbounded-node guard returns true even under a restrictive extent.
        var region = regionLength == 0 ? null : new double[regionLength];
        var node = new Domain.TileNode { BoundingVolume = new Domain.BoundingVolume { Region = region! } };
        var filter = new Proto.Extent3D { Extent = new Proto.Extent { Xmin = 100, Ymin = 100, Xmax = 110, Ymax = 110 } };

        SceneTileCatalog.IntersectsExtent(node, filter).Should().BeTrue();
    }

    [UnitTest]
    public void Build_WithContentsArray_EmitsEntryPerContentWithUniqueIds()
    {
        var doc = JsonSerializer.Deserialize(
            """{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":10,"contents":[{"uri":"a.glb"},{"uri":"sub/b.b3dm"}],"children":[{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":5,"content":{"uri":"child.glb"}}]}}""",
            Domain.TilesetJsonContext.Default.TilesetDocument)!;

        var entries = SceneTileCatalog.Build(doc);

        entries.Select(e => e.NodeId).Should().Equal("0", "0-c0", "0-c1", "0-0");
        entries[0].ContentUri.Should().BeNull();
        entries[0].ChildIds.Should().Equal("0-c0", "0-c1", "0-0");
        entries[1].ContentUri.Should().Be("a.glb");
        entries[2].ContentUri.Should().Be("sub/b.b3dm");
        entries[3].ContentUri.Should().Be("child.glb");
    }

    [UnitTest]
    public void Build_WithBothContentAndContents_ThrowsInvalidDataException()
    {
        var doc = new Domain.TilesetDocument
        {
            Root = new Domain.TileNode
            {
                Content = new Domain.TileContent { Uri = "a.glb" },
                Contents = [new Domain.TileContent { Uri = "b.glb" }],
            },
        };

        var act = () => SceneTileCatalog.Build(doc);

        act.Should().Throw<InvalidDataException>().WithMessage("*content and contents*");
    }

    [UnitTest]
    public async Task BuildAsync_WithNestedTilesetAndContents_ResolvesRelativeUris()
    {
        var root = JsonSerializer.Deserialize(
            """{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":10,"contents":[{"uri":"root.glb"},{"uri":"sub/child.json"}]}}""",
            Domain.TilesetJsonContext.Default.TilesetDocument)!;
        var nested = JsonSerializer.Deserialize(
            """{"asset":{"version":"1.1"},"geometricError":10,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":5,"content":{"uri":"./mesh.b3dm"},"children":[{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":1,"content":{"uri":"deep/leaf.glb"}}]}}""",
            Domain.TilesetJsonContext.Default.TilesetDocument)!;

        var entries = await SceneTileCatalog.BuildAsync(
            root,
            new NestedTilesetLoadOptions(
                "tileset.json",
                (uri, _) =>
                {
                    uri.Should().Be("sub/child.json");
                    return Task.FromResult(nested);
                }),
            CancellationToken.None);

        entries.Select(e => (e.NodeId, e.ContentUri, e.Lod)).Should().Equal(
            ("0", null, 0),
            ("0-c0", "root.glb", 0),
            ("0-c1", "sub/mesh.b3dm", 0),
            ("0-c1-0", "sub/deep/leaf.glb", 1));
    }

    [UnitTest]
    public async Task BuildAsync_WithCyclicNestedTileset_ThrowsInvalidDataException()
    {
        var root = new Domain.TilesetDocument
        {
            Root = new Domain.TileNode
            {
                Content = new Domain.TileContent { Uri = "sub/a.json" },
            },
        };
        var selfRef = new Domain.TilesetDocument
        {
            Root = new Domain.TileNode
            {
                Content = new Domain.TileContent { Uri = "a.json" },
            },
        };

        var act = async () => await SceneTileCatalog.BuildAsync(
            root,
            new NestedTilesetLoadOptions(
                "tileset.json",
                (uri, _) => Task.FromResult(uri == "sub/a.json" ? selfRef : root)),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*Cyclic nested tileset*");
    }

    [UnitTest]
    public async Task BuildAsync_WithSharedNonCyclicNestedTileset_AllowsReuse()
    {
        var shared = new Domain.TilesetDocument
        {
            Root = new Domain.TileNode
            {
                Content = new Domain.TileContent { Uri = "leaf.glb" },
            },
        };
        var root = new Domain.TilesetDocument
        {
            Root = new Domain.TileNode
            {
                Contents =
                [
                    new Domain.TileContent { Uri = "shared/part.json" },
                    new Domain.TileContent { Uri = "shared/part.json" },
                ],
            },
        };

        var entries = await SceneTileCatalog.BuildAsync(
            root,
            new NestedTilesetLoadOptions("tileset.json", (_, _) => Task.FromResult(shared)),
            CancellationToken.None);

        entries.Where(e => e.ContentUri is not null).Select(e => (e.NodeId, e.ContentUri)).Should().Equal(
            ("0-c0", "shared/leaf.glb"),
            ("0-c1", "shared/leaf.glb"));
    }

    [UnitTest]
    public async Task BuildAsync_ExceedingMaxNestingDepth_ThrowsInvalidDataException()
    {
        var doc = new Domain.TilesetDocument
        {
            Root = new Domain.TileNode
            {
                Content = new Domain.TileContent { Uri = "next.json" },
            },
        };
        var counter = 0;

        var act = async () => await SceneTileCatalog.BuildAsync(
            doc,
            new NestedTilesetLoadOptions(
                "tileset.json",
                (_, _) => Task.FromResult(new Domain.TilesetDocument
                {
                    Root = new Domain.TileNode
                    {
                        Content = new Domain.TileContent { Uri = $"d{++counter}/next.json" },
                    },
                })),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage($"*more than {SceneTileCatalog.MaxNestingDepth} levels deep*");
    }

    [UnitTest]
    public async Task BuildAsync_WithExponentialNonCyclicDag_ThrowsInvalidDataException()
    {
        var leaf = new Domain.TilesetDocument { Root = new Domain.TileNode { Content = new Domain.TileContent { Uri = "leaf.glb" } } };
        var levels = new Dictionary<string, Domain.TilesetDocument>(StringComparer.Ordinal)
        {
            ["d11.json"] = leaf,
        };
        for (var i = 10; i >= 0; i--)
        {
            var next = $"d{i + 1}.json";
            levels[$"d{i}.json"] = new Domain.TilesetDocument
            {
                Root = new Domain.TileNode
                {
                    Contents = [new Domain.TileContent { Uri = next }, new Domain.TileContent { Uri = next }],
                },
            };
        }

        var loads = 0;
        var act = async () => await SceneTileCatalog.BuildAsync(
            levels["d0.json"],
            new NestedTilesetLoadOptions("d0.json", (uri, _) =>
            {
                loads++;
                return Task.FromResult(levels[uri]);
            }),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage($"*maximum of {SceneTileCatalog.MaxNestedTilesetExpansions} nested tileset expansions*");
        loads.Should().Be(SceneTileCatalog.MaxNestedTilesetExpansions);
    }

    [UnitTest]
    public void Build_ExceedingMaxCatalogEntries_ThrowsInvalidDataException()
    {
        var contents = Enumerable.Range(0, SceneTileCatalog.MaxCatalogEntries + 1)
            .Select(static i => new Domain.TileContent { Uri = $"t{i}.glb" })
            .ToArray();
        var doc = new Domain.TilesetDocument { Root = new Domain.TileNode { Contents = contents } };

        var act = () => SceneTileCatalog.Build(doc);

        act.Should().Throw<InvalidDataException>()
            .WithMessage($"*maximum of {SceneTileCatalog.MaxCatalogEntries} catalog entries*");
    }
}
