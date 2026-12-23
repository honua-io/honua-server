// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using NetTopologySuite.Features;
using NtsPolygon = NetTopologySuite.Geometries.Polygon;
using static Honua.Server.Tests.Features.Geoprocessing.Execution.ManagedExecutorTestHarness;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class OverlayExecutorTests
{
    private static readonly string[] ExpectedAppendedFields = { "id", "name" };

    [UnitTest]
    public async Task Clip_TruncatesInputGeometryToClipUnion()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("name", "tile")));
        var clip = Uri(Feature(Box(5, 0, 15, 10)));

        var (status, uri) = await RunAsync(
            new OverlayClipExecutor(Options()),
            OverlayClipExecutor.HandledProcessId,
            ("input", input),
            ("clip", clip));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Attributes.GetOptionalValue("name").Should().Be("tile");
        features[0].Geometry.Area.Should().BeApproximately(50, 1e-6, "the eastern half (x:5..10) survives the clip");
    }

    [UnitTest]
    public async Task Clip_DropsFeaturesOutsideClipRegion()
    {
        var input = Uri(Feature(Box(0, 0, 1, 1)), Feature(Box(100, 100, 101, 101)));
        var clip = Uri(Feature(Box(0, 0, 10, 10)));

        var (status, uri) = await RunAsync(
            new OverlayClipExecutor(Options()),
            OverlayClipExecutor.HandledProcessId,
            ("input", input),
            ("clip", clip));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle("only the feature overlapping the clip survives");
    }

    [UnitTest]
    public async Task Erase_RemovesOverlapWithEraseUnion()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("name", "tile")));
        var erase = Uri(Feature(Box(5, 0, 15, 10)));

        var (status, uri) = await RunAsync(
            new OverlayEraseExecutor(Options()),
            OverlayEraseExecutor.HandledProcessId,
            ("input", input),
            ("erase", erase));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Geometry.Area.Should().BeApproximately(50, 1e-6, "the western half (x:0..5) remains after erase");
    }

    [UnitTest]
    public async Task Erase_FullyCoveredFeatureIsDropped()
    {
        var input = Uri(Feature(Box(2, 2, 4, 4)));
        var erase = Uri(Feature(Box(0, 0, 10, 10)));

        var (status, uri) = await RunAsync(
            new OverlayEraseExecutor(Options()),
            OverlayEraseExecutor.HandledProcessId,
            ("input", input),
            ("erase", erase));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().BeEmpty();
    }

    [UnitTest]
    public async Task Intersect_EmitsPairwiseIntersectionWithMergedAttributes()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("zone", "A")));
        var overlay = Uri(Feature(Box(5, 5, 15, 15), ("cls", "X")));

        var (status, uri) = await RunAsync(
            new OverlayIntersectExecutor(Options()),
            OverlayIntersectExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Geometry.Area.Should().BeApproximately(25, 1e-6);
        features[0].Attributes.GetOptionalValue("zone").Should().Be("A");
        features[0].Attributes.GetOptionalValue("cls").Should().Be("X");
    }

    [UnitTest]
    public async Task Intersect_ChainedTwice_KeepsEveryCollidingAttribute()
    {
        var parcels = Uri(Feature(Box(0, 0, 10, 10), ("name", "parcel")));
        var floodZones = Uri(Feature(Box(0, 0, 10, 10), ("name", "flood")));
        var schools = Uri(Feature(Box(0, 0, 10, 10), ("name", "school")));

        var (_, first) = await RunAsync(
            new OverlayIntersectExecutor(Options()),
            OverlayIntersectExecutor.HandledProcessId,
            ("input", parcels),
            ("overlay", floodZones));
        var (status, second) = await RunAsync(
            new OverlayIntersectExecutor(Options()),
            OverlayIntersectExecutor.HandledProcessId,
            ("input", first!),
            ("overlay", schools));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var attributes = ReadFeatures(second!).Should().ContainSingle().Which.Attributes;
        new[] { "parcel", "flood", "school" }.Should().BeSubsetOf(
            attributes.GetNames().Select(name => attributes.GetOptionalValue(name) as string));
    }

    [UnitTest]
    public async Task Union_EmitsInputOnlyOverlayOnlyAndIntersectionPieces()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("zone", "A")));
        var overlay = Uri(Feature(Box(5, 0, 15, 10), ("cls", "X")));

        var (status, uri) = await RunAsync(
            new OverlayUnionExecutor(Options()),
            OverlayUnionExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(3, "input-only, overlay-only, and the intersection piece");
        features.Sum(f => f.Geometry.Area).Should().BeApproximately(150, 1e-6, "the three disjoint pieces tile the full union area");
        features.Should().Contain(f => Equals(f.Attributes.GetOptionalValue("OVERLAY_cls"), "X"));
    }

    [UnitTest]
    public async Task Union_SharedColumnName_PrefixesOverlayAttributesOnEveryPiece()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("NAME", "parcel")));
        var overlay = Uri(Feature(Box(5, 0, 15, 10), ("NAME", "flood")));

        var (status, uri) = await RunAsync(
            new OverlayUnionExecutor(Options()),
            OverlayUnionExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        var overlayOnly = features.Should().ContainSingle(f => f.Geometry.EnvelopeInternal.MinX >= 10 - 1e-9).Which;
        overlayOnly.Attributes.GetOptionalValue("OVERLAY_NAME").Should().Be("flood");
        overlayOnly.Attributes.GetOptionalValue("NAME").Should().BeNull("an overlay value never lands in the input's column");
        var intersection = features.Should().ContainSingle(f => f.Geometry.EnvelopeInternal.MinX >= 5 - 1e-9 && f.Geometry.EnvelopeInternal.MaxX <= 10 + 1e-9).Which;
        intersection.Attributes.GetOptionalValue("NAME").Should().Be("parcel");
        intersection.Attributes.GetOptionalValue("OVERLAY_NAME").Should().Be("flood");
        features.Where(f => !Equals(f.Attributes.GetOptionalValue("NAME"), null))
            .Should().OnlyContain(f => Equals(f.Attributes.GetOptionalValue("NAME"), "parcel"));
    }

    [UnitTest]
    public async Task Union_InputAlreadyHoldsPrefixedName_OverlayFieldKeepsOneNameOnEveryPiece()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("OVERLAY_NAME", "input")));
        var overlay = Uri(Feature(Box(5, 0, 15, 10), ("NAME", "flood")));

        var (status, uri) = await RunAsync(
            new OverlayUnionExecutor(Options()),
            OverlayUnionExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var withOverlay = ReadFeatures(uri!).Where(f => f.Geometry.EnvelopeInternal.MaxX > 10 - 1e-9 || f.Geometry.EnvelopeInternal.MinX >= 5 - 1e-9).ToList();
        withOverlay.Should().HaveCount(2, "the intersection and the overlay-only piece");
        withOverlay.Should().OnlyContain(f => Equals(f.Attributes.GetOptionalValue("OVERLAY_OVERLAY_NAME"), "flood"));
    }

    [UnitTest]
    public async Task Union_OverlayHoldsBothNameAndPrefixedName_EachOverlayFieldKeepsItsOwnColumn()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("OVERLAY_NAME", "input")));
        var overlay = Uri(Feature(Box(5, 0, 15, 10), ("NAME", "flood"), ("OVERLAY_NAME", "zone-a")));

        var (status, uri) = await RunAsync(
            new OverlayUnionExecutor(Options()),
            OverlayUnionExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var withOverlay = ReadFeatures(uri!).Where(f => f.Geometry.EnvelopeInternal.MaxX > 10 - 1e-9 || f.Geometry.EnvelopeInternal.MinX >= 5 - 1e-9).ToList();
        withOverlay.Should().HaveCount(2, "the intersection and the overlay-only piece");
        withOverlay.Should().OnlyContain(f =>
            Equals(f.Attributes.GetOptionalValue("OVERLAY_OVERLAY_NAME"), "flood")
            && Equals(f.Attributes.GetOptionalValue("OVERLAY_OVERLAY_OVERLAY_NAME"), "zone-a"));
    }

    [UnitTest]
    public async Task Merge_CombinesBothLayers()
    {
        var input = Uri(Feature(Point(0, 0), ("src", "a")));
        var merge = Uri(Feature(Point(1, 1), ("src", "b")), Feature(Point(2, 2), ("src", "c")));

        var (status, uri) = await RunAsync(
            new OverlayMergeExecutor(Options()),
            OverlayMergeExecutor.HandledProcessId,
            ("input", input),
            ("merge", merge));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().HaveCount(3);
    }

    [UnitTest]
    public async Task Merge_EmptyInputs_ProduceEmptyOutput()
    {
        var (status, uri) = await RunAsync(
            new OverlayMergeExecutor(Options()),
            OverlayMergeExecutor.HandledProcessId,
            ("input", Uri()),
            ("merge", Uri()));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().BeEmpty();
    }

    [UnitTest]
    public async Task Append_ProjectsSourceOntoTargetSchema()
    {
        var target = Uri(Feature(Point(0, 0), ("id", 1), ("name", "t")));
        // Source has an extra field 'extra' (must be dropped) and is missing 'name'.
        var append = Uri(Feature(Point(5, 5), ("id", 2), ("extra", "drop-me")));

        var (status, uri) = await RunAsync(
            new DataManagementAppendExecutor(Options()),
            DataManagementAppendExecutor.HandledProcessId,
            ("input", target),
            ("append", append));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        var appended = features[1];
        appended.Attributes.GetNames().Should().BeEquivalentTo(ExpectedAppendedFields, "only target fields are kept");
        appended.Attributes.GetOptionalValue("name").Should().BeNull("the source lacks 'name'");
        appended.Attributes.Exists("extra").Should().BeFalse("the non-target field is dropped");
    }

    [UnitTest]
    public async Task Append_FieldMapRemapsSourceFieldNames()
    {
        var target = Uri(Feature(Point(0, 0), ("population", 0L)));
        var append = Uri(Feature(Point(5, 5), ("pop", 42L)));

        var (status, uri) = await RunAsync(
            new DataManagementAppendExecutor(Options()),
            DataManagementAppendExecutor.HandledProcessId,
            ("input", target),
            ("append", append),
            ("fieldMap", "pop:population"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        Convert.ToInt64(features[1].Attributes.GetOptionalValue("population"), CultureInfo.InvariantCulture)
            .Should().Be(42);
    }

    [UnitTest]
    public async Task Split_ByFeatureClipsAndTagsPerZone()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("name", "tile")));
        var split = Uri(
            Feature(Box(0, 0, 5, 10), ("region", "west")),
            Feature(Box(5, 0, 10, 10), ("region", "east")));

        var (status, uri) = await RunAsync(
            new OverlaySplitExecutor(Options()),
            OverlaySplitExecutor.HandledProcessId,
            ("input", input),
            ("split", split),
            ("splitField", "region"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        features.Select(f => f.Attributes.GetOptionalValue("SPLIT_TARGET"))
            .Should().BeEquivalentTo(new object[] { "west", "east" });
        features.Should().OnlyContain(f => Math.Abs(f.Geometry.Area - 50) < 1e-6);
    }

    [UnitTest]
    public async Task Split_ByFieldTagsWithoutClipping()
    {
        var input = Uri(
            Feature(Point(0, 0), ("cat", "a")),
            Feature(Point(1, 1), ("cat", "b")),
            Feature(Point(2, 2), ("cat", "a")));

        var (status, uri) = await RunAsync(
            new OverlaySplitExecutor(Options()),
            OverlaySplitExecutor.HandledProcessId,
            ("input", input),
            ("splitField", "cat"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(3);
        features.Count(f => Equals(f.Attributes.GetOptionalValue("SPLIT_TARGET"), "a")).Should().Be(2);
    }

    [UnitTest]
    public async Task Intersect_PolygonsSharingOnlyAnEdge_EmitNoCrossFeatures()
    {
        var input = Uri(Feature(Box(0, 0, 1, 1), ("zone", "A")), Feature(Box(1, 0, 2, 1), ("zone", "B")));
        var overlay = Uri(Feature(Box(0, 0, 1, 1), ("cls", "A")), Feature(Box(1, 0, 2, 1), ("cls", "B")));

        var (status, uri) = await RunAsync(
            new OverlayIntersectExecutor(Options()),
            OverlayIntersectExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2, "the shared edge is contact, not overlap");
        features.Should().OnlyContain(f => f.Geometry is NtsPolygon);
        features.Should().OnlyContain(f => Equals(f.Attributes.GetOptionalValue("zone"), f.Attributes.GetOptionalValue("cls")));
    }

    [UnitTest]
    public async Task Union_AdjacentPolygons_EmitNoBoundaryPiece()
    {
        var input = Uri(Feature(Box(0, 0, 1, 1), ("zone", "A")));
        var overlay = Uri(Feature(Box(1, 0, 2, 1), ("cls", "X")));

        var (status, uri) = await RunAsync(
            new OverlayUnionExecutor(Options()),
            OverlayUnionExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2, "input-only and overlay-only pieces; the shared edge is no piece");
        features.Should().OnlyContain(f => f.Geometry is NtsPolygon);
    }

    [UnitTest]
    public async Task Clip_PolygonTouchingClipBoundary_IsDropped()
    {
        var input = Uri(Feature(Box(0, 0, 1, 1), ("name", "outside")), Feature(Box(1, 0, 2, 1), ("name", "inside")));
        var clip = Uri(Feature(Box(1, 0, 3, 1)));

        var (status, uri) = await RunAsync(
            new OverlayClipExecutor(Options()),
            OverlayClipExecutor.HandledProcessId,
            ("input", input),
            ("clip", clip));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var clipped = ReadFeatures(uri!).Should().ContainSingle().Subject;
        clipped.Attributes.GetOptionalValue("name").Should().Be("inside");
        clipped.Geometry.Should().BeOfType<NtsPolygon>();
    }

    [UnitTest]
    public async Task Split_ZoneTouchingOnlyAnEdge_GetsNoPiece()
    {
        var input = Uri(Feature(Box(0, 0, 10, 10), ("name", "tile")));
        var split = Uri(
            Feature(Box(0, 0, 10, 10), ("region", "inside")),
            Feature(Box(0, 10, 10, 20), ("region", "north")));

        var (status, uri) = await RunAsync(
            new OverlaySplitExecutor(Options()),
            OverlaySplitExecutor.HandledProcessId,
            ("input", input),
            ("split", split),
            ("splitField", "region"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var piece = ReadFeatures(uri!).Should().ContainSingle().Subject;
        piece.Attributes.GetOptionalValue("SPLIT_TARGET").Should().Be("inside");
    }

    [UnitTest]
    public void OverlayIntersection_OverlapPlusEdgeContact_KeepsOnlyTheArea()
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326);
        var overlay = factory.CreateMultiPolygon([Box(5, 5, 15, 15), Box(10, -5, 12, 2)]);

        var piece = OverlayExecutorSupport.OverlayIntersection(Box(0, 0, 10, 10), overlay);

        piece.Should().BeOfType<NtsPolygon>();
        piece!.Area.Should().BeApproximately(25, 1e-9);
        piece.SRID.Should().Be(4326);
    }

    [UnitTest]
    public void OverlayIntersection_CrossingLines_KeepsTheCrossingPoint()
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326);
        var east = factory.CreateLineString([new(0, 5), new(10, 5)]);
        var north = factory.CreateLineString([new(5, 0), new(5, 10)]);

        var piece = OverlayExecutorSupport.OverlayIntersection(east, north);

        piece.Should().BeOfType<NetTopologySuite.Geometries.Point>();
        piece!.Coordinate.Should().Be(new NetTopologySuite.Geometries.Coordinate(5, 5));
    }

    [UnitTest]
    public async Task Clip_MissingClipLayer_FailsCleanly()
    {
        var (status, _) = await RunAsync(
            new OverlayClipExecutor(Options()),
            OverlayClipExecutor.HandledProcessId,
            ("input", Uri(Feature(Box(0, 0, 1, 1)))));

        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task Intersect_InconsistentInputAttributePresence_PrefixesOverlayFieldOnEveryRow()
    {
        var input = Uri(
            Feature(Box(0, 0, 10, 10), ("id", 1), ("name", "row-a")),
            Feature(Box(20, 0, 30, 10), ("id", 2)));
        var overlay = Uri(Feature(Box(0, 0, 30, 10), ("name", "overlay-val")));

        var (status, uri) = await RunAsync(
            new OverlayIntersectExecutor(Options()),
            OverlayIntersectExecutor.HandledProcessId,
            ("input", input),
            ("overlay", overlay));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);

        var rowA = features.Single(f => Convert.ToInt32(f.Attributes.GetOptionalValue("id"), System.Globalization.CultureInfo.InvariantCulture) == 1);
        var rowB = features.Single(f => Convert.ToInt32(f.Attributes.GetOptionalValue("id"), System.Globalization.CultureInfo.InvariantCulture) == 2);

        rowA.Attributes.GetOptionalValue("name").Should().Be("row-a");
        rowA.Attributes.GetOptionalValue("OVERLAY_name").Should().Be("overlay-val");
        rowB.Attributes.Exists("name").Should().BeFalse("row B had no source 'name', so the overlay value must stay prefixed");
        rowB.Attributes.GetOptionalValue("OVERLAY_name").Should().Be("overlay-val");
    }
}
