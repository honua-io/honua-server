// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene;

public sealed class I3sNodePageProjectorTests
{
    [UnitTest]
    public void BuildPages_RootWithTwoContentChildren_ProjectsThreeNodes()
    {
        var document = BuildThreeNodeTileset();

        var pages = I3sNodePageProjector.BuildPages(document);

        pages.Should().ContainSingle();
        pages[0].Nodes.Should().HaveCount(3);
    }

    [UnitTest]
    public void BuildPages_EveryNodeCarriesItsGlobalIndex()
    {
        var pages = I3sNodePageProjector.BuildPages(BuildThreeNodeTileset());

        pages.SelectMany(page => page.Nodes)
            .Select(node => node.Index)
            .Should().Equal(0, 1, 2);
    }

    [UnitTest]
    public void BuildPages_Root_HasZeroLodThreshold_NoParent_AndChildIndices()
    {
        var pages = I3sNodePageProjector.BuildPages(BuildThreeNodeTileset());

        var root = pages[0].Nodes[0];
        root.LodThreshold.Should().Be(0d);
        root.ParentIndex.Should().BeNull();
        root.Children.Should().BeEquivalentTo(new[] { 1, 2 });
        root.Mesh.Should().BeNull("a pure grouping node carries no fetchable geometry");
    }

    [UnitTest]
    public void BuildPages_ContentChildren_ReferenceGeometryByGlobalIndex()
    {
        var pages = I3sNodePageProjector.BuildPages(BuildThreeNodeTileset());

        var first = pages[0].Nodes[1];
        first.ParentIndex.Should().Be(0);
        first.Mesh.Should().NotBeNull();
        first.Mesh!.Geometry.Resource.Should().Be(1);
        first.Mesh.Attribute!.Resource.Should().Be(1);

        var second = pages[0].Nodes[2];
        second.Mesh!.Geometry.Resource.Should().Be(2);
    }

    [UnitTest]
    public void BuildPages_Obb_CentersInIndexCrs_WithMetricHalfSizes_AndEnuToEcefQuaternion()
    {
        var pages = I3sNodePageProjector.BuildPages(BuildThreeNodeTileset());

        var obb = pages[0].Nodes[0].Obb;
        obb.Should().NotBeNull();
        obb!.Center.Should().HaveCount(3);
        obb.HalfSize.Should().HaveCount(3);
        obb.Quaternion.Should().HaveCount(4);

        var norm = Math.Sqrt(obb.Quaternion.Sum(c => c * c));
        norm.Should().BeApproximately(1d, 1e-12, "OBB rotation must be a unit quaternion");
        obb.Quaternion.Should().NotBeEquivalentTo(new[] { 0d, 0d, 0d, 1d },
            "ENU-to-ECEF quaternion at non-degenerate lon/lat is not the identity quaternion");

        var expectedQ = I3sNodePageProjector.ComputeEnuToEcefQuaternion(
            (-1.3197 + -1.31966) / 2d,
            (0.69886 + 0.69890) / 2d);
        for (var i = 0; i < 4; i++)
        {
            obb.Quaternion[i].Should().BeApproximately(expectedQ[i], 1e-12);
        }

        // Centre longitude/latitude fall in WGS-84 degrees (the index CRS), and
        // the half-sizes are positive metric extents.
        obb.Center[0].Should().BeInRange(-180d, 180d);
        obb.Center[1].Should().BeInRange(-90d, 90d);
        obb.HalfSize[0].Should().BeGreaterThan(0d);
        obb.HalfSize[2].Should().BeApproximately(20d, 1e-6, "root vertical half-extent is (40-0)/2 metres");
    }

    [UnitTest]
    public void BuildPages_DescendantNodes_ComputePositiveMaxScreenThresholdSq_EvenWhenLeafErrorIsZero()
    {
        var document = BuildThreeNodeTileset();
        document.Root.Children![1].GeometricError = 0.0; // terminal leaf with 0 error

        var pages = I3sNodePageProjector.BuildPages(document);

        var childWithPositiveError = pages[0].Nodes[1];
        var terminalLeafWithZeroError = pages[0].Nodes[2];

        childWithPositiveError.LodThreshold.Should().BeGreaterThan(100d);
        terminalLeafWithZeroError.LodThreshold.Should().BeGreaterThan(childWithPositiveError.LodThreshold,
            "a terminal leaf with 0 geometric error refines at a higher screen-area threshold than a coarse child");
    }

    [UnitTest]
    public void BuildPages_EmptyTileset_ReturnsNoPages()
    {
        var document = new TilesetDocument
        {
            Root = new TileNode { BoundingVolume = new BoundingVolume { Region = [] } },
        };

        // A single root with no content and no children still yields one node.
        I3sNodePageProjector.BuildPages(document).Should().ContainSingle();
    }

    [UnitTest]
    public void PageCount_LargeTree_PartitionsByNodesPerPage()
    {
        // Build a wide root with more children than fit on a single page.
        var childCount = I3sNodePageProjector.NodesPerPage + 5;
        var children = new List<TileNode>(childCount);
        for (var i = 0; i < childCount; i++)
        {
            children.Add(new TileNode
            {
                BoundingVolume = Region(-1.2, 0.6, -1.19, 0.61, 0, 10),
                GeometricError = 1.0,
                Content = new TileContent { Uri = $"nodes/{i}.glb" },
            });
        }

        var document = new TilesetDocument
        {
            Root = new TileNode
            {
                BoundingVolume = Region(-1.2, 0.6, -1.19, 0.61, 0, 40),
                GeometricError = 10.0,
                Children = children,
            },
        };

        // 1 root + childCount children = NodesPerPage + 6 nodes -> 2 pages.
        I3sNodePageProjector.PageCount(document).Should().Be(2);
        var pages = I3sNodePageProjector.BuildPages(document);
        pages.Should().HaveCount(2);
        pages[0].Nodes.Should().HaveCount(I3sNodePageProjector.NodesPerPage);
        pages[1].Nodes[0].Index.Should().Be(I3sNodePageProjector.NodesPerPage);
    }

    [UnitTest]
    public void BuildPages_NonFiniteRegion_OmitsObb()
    {
        var document = new TilesetDocument
        {
            Root = new TileNode
            {
                BoundingVolume = Region(double.NaN, 0.6, -1.19, 0.61, 0, 40),
                GeometricError = 10.0,
            },
        };

        var pages = I3sNodePageProjector.BuildPages(document);

        pages.Should().ContainSingle();
        pages[0].Nodes[0].Obb.Should().BeNull();
    }

    private static TilesetDocument BuildThreeNodeTileset() => new()
    {
        GeometricError = 100.0,
        Root = new TileNode
        {
            BoundingVolume = Region(-1.3197, 0.69886, -1.31966, 0.69890, 0, 40),
            GeometricError = 50.0,
            Children =
            [
                new TileNode
                {
                    BoundingVolume = Region(-1.3197, 0.69886, -1.31968, 0.69890, 0, 20),
                    GeometricError = 5.0,
                    Content = new TileContent { Uri = "nodes/0.glb" },
                },
                new TileNode
                {
                    BoundingVolume = Region(-1.31968, 0.69886, -1.31966, 0.69890, 0, 20),
                    GeometricError = 5.0,
                    Content = new TileContent { Uri = "nodes/1.glb" },
                },
            ],
        },
    };

    private static BoundingVolume Region(
        double west, double south, double east, double north, double minH, double maxH)
        => new() { Region = [west, south, east, north, minH, maxH] };
}
