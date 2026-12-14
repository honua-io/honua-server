// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20BboxParsingTests
{
    [UnitTest]
    public void CreateBboxFilter_OrdinaryGeographicBox_AllocatesLessThanOneKiB()
    {
        var parts = Wfs20Handler.SplitBbox("21.30,-158.12,21.55,-157.67");
        var crs = Wfs20Handler.ResolveBboxCrs(parts, 4326);
        _ = Wfs20Handler.CreateBboxFilter(parts, crs, wfsVersion: null);

        var start = GC.GetAllocatedBytesForCurrentThread();
        var filter = Wfs20Handler.CreateBboxFilter(parts, crs, wfsVersion: null);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        filter.Geometry.Should().HaveCount(93);
        allocated.Should().BeLessThan(1024);
    }

    [UnitTheory]
    [InlineData("21.30,-158.12,21.55,-157.67,urn:ogc:def:crs:EPSG::4326", "2.0.0")]
    [InlineData("-158.12,21.30,-157.67,21.55", "1.1.0")]
    [InlineData("-158.12,21.30,-157.67,21.55,EPSG:4326", "1.0.0")]
    [InlineData("-158.12,21.30,-157.67,21.55,CRS84", "2.0.0")]
    [InlineData("-158.12,21.30,-157.67,21.55,EPSG:3857", "2.0.0")]
    public void CreateBboxFilter_MatchesOriginalPolygonBytes(string bbox, string version)
    {
        var parts = Wfs20Handler.SplitBbox(bbox);
        var crs = Wfs20Handler.ResolveBboxCrs(parts, 4326);
        var polygon = new GeometryFactory().CreatePolygon(
        [
            new Coordinate(-158.12, 21.30), new Coordinate(-157.67, 21.30),
            new Coordinate(-157.67, 21.55), new Coordinate(-158.12, 21.55),
            new Coordinate(-158.12, 21.30)
        ]);

        var filter = Wfs20Handler.CreateBboxFilter(parts, crs, version);

        filter.Geometry.Should().Equal(new WKBWriter().Write(polygon));
    }

    [UnitTest]
    public void ParseBboxFilter_WithExplicitCrs_ParsesFiveTokenForm()
    {
        var resource = CreateResource();

        var spatialFilter = InvokeParseBboxFilter("0,0,1000,1000,EPSG:3857", resource);

        spatialFilter.Srid.Should().Be(3857);
        spatialFilter.SpatialRelationship.Should().Be(SpatialRelationship.Intersects);
        new WKBReader().Read(spatialFilter.Geometry).Should().BeOfType<Polygon>();
    }

    [UnitTest]
    public void ParseBboxFilter_WithDatelineCrossingGeographicBounds_ReturnsMultipolygon()
    {
        var resource = CreateResource();

        var spatialFilter = InvokeParseBboxFilter("170,-10,-170,10,CRS84", resource);

        spatialFilter.Srid.Should().Be(4326);
        spatialFilter.SpatialRelationship.Should().Be(SpatialRelationship.Intersects);
        var factory = new GeometryFactory();
        var expected = factory.CreateMultiPolygon(
        [
            factory.CreatePolygon(
            [
                new Coordinate(170, -10), new Coordinate(180, -10), new Coordinate(180, 10),
                new Coordinate(170, 10), new Coordinate(170, -10)
            ]),
            factory.CreatePolygon(
            [
                new Coordinate(-180, -10), new Coordinate(-170, -10), new Coordinate(-170, 10),
                new Coordinate(-180, 10), new Coordinate(-180, -10)
            ])
        ]);
        spatialFilter.Geometry.Should().Equal(new WKBWriter().Write(expected));
        spatialFilter.AntimeridianSplit.Should().BeTrue();
        spatialFilter.IsSimpleEnvelope.Should().BeFalse();
        spatialFilter.EnvelopeMinX.Should().BeNull();
    }

    [UnitTest]
    public void ParseBboxFilter_AtProjectedCoordinateLengthLimit_ExcludesCrsFromLimit()
    {
        const string suffix = ",0,1000,1000";
        var coordinates = new string('0', 1024 - suffix.Length) + suffix;

        var filter = InvokeParseBboxFilter($"{coordinates},EPSG:3857", CreateResource());

        filter.EnvelopeMaxX.Should().Be(1000);
    }

    [UnitTest]
    public void ParseBboxFilter_OverlongProjectedCoordinates_RejectsBeforeParsing()
    {
        var zeros = new string('0', 1024);
        var act = () => InvokeParseBboxFilter($"{zeros},0,1000,1000,EPSG:3857", CreateResource());

        act.Should().Throw<Wfs20Handler.WfsQueryException>().WithMessage("*BBOX*");
    }

    [UnitTheory]
    [InlineData("urn:ogc:def:crs:EPSG:6.9:25831", 25831)]
    [InlineData("urn:x-ogc:def:crs:EPSG::4326", 4326)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", 4326)]
    [InlineData("urn:ogc:def:crs:OGC:2:84", 4326)]
    [InlineData("CRS:84", 4326)]
    public void ParseBboxFilter_WithVersionedUrnsAndCrs84Aliases_ResolvesExpectedSrid(string crs, int expectedSrid)
    {
        var resource = CreateResource();

        var spatialFilter = InvokeParseBboxFilter($"0,0,10,10,{crs}", resource);

        spatialFilter.Srid.Should().Be(expectedSrid);
    }

    [UnitTheory]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", true)]
    [InlineData("urn:ogc:def:crs:OGC:2:84", true)]
    [InlineData("CRS:84", true)]
    [InlineData("urn:x-ogc:def:crs:EPSG::4326", false)]
    [InlineData("urn:ogc:def:crs:EPSG:6.9:25831", false)]
    public void IsCrs84Request_RecognizesAllCrs84VariantsAndDistinguishesEpsgUrns(string srsName, bool expected)
    {
        Wfs20Handler.IsCrs84Request(srsName).Should().Be(expected);
    }

    [UnitTest]
    public void ParseBboxFilter_WithGeographicBoxPastWorldBounds_ClampsToWorldExtent()
    {
        var resource = CreateResource();

        var spatialFilter = InvokeParseBboxFilter("-200,-100,200,100,urn:ogc:def:crs:OGC:1.3:CRS84", resource);

        spatialFilter.EnvelopeMinX.Should().Be(-180);
        spatialFilter.EnvelopeMinY.Should().Be(-90);
        spatialFilter.EnvelopeMaxX.Should().Be(180);
        spatialFilter.EnvelopeMaxY.Should().Be(90);
    }

    [UnitTest]
    public void ParseBboxFilter_WithLatitudeFirstBoxPastWorldBounds_ClampsEachAxisToItsRange()
    {
        var resource = CreateResource();

        var spatialFilter = InvokeParseBboxFilter("-100,-200,100,200,urn:ogc:def:crs:EPSG::4326", resource);

        spatialFilter.EnvelopeMinX.Should().Be(-180);
        spatialFilter.EnvelopeMinY.Should().Be(-90);
        spatialFilter.EnvelopeMaxX.Should().Be(180);
        spatialFilter.EnvelopeMaxY.Should().Be(90);
    }

    [UnitTest]
    public void ParseBboxFilter_WithNonFiniteGeographicOrdinate_StillRejects()
    {
        var act = () => InvokeParseBboxFilter("-Infinity,-10,10,10,CRS84", CreateResource());

        act.Should().Throw<Exception>();
    }

    [UnitTest]
    public void ParseBboxFilter_WithNorthingFirstProjectedCrs_ReadsNorthingThenEasting()
    {
        var parts = Wfs20Handler.SplitBbox("3200000,4300000,3220000,4340000,urn:ogc:def:crs:EPSG::3035");
        var northingFirst = Wfs20Handler.ResolveBboxCrs(parts, 4326) with { AxisOrder = AxisOrder.NorthEast };

        var spatialFilter = Wfs20Handler.CreateBboxFilter(parts, northingFirst, wfsVersion: null);

        spatialFilter.EnvelopeMinX.Should().Be(4300000);
        spatialFilter.EnvelopeMinY.Should().Be(3200000);
        spatialFilter.EnvelopeMaxX.Should().Be(4340000);
        spatialFilter.EnvelopeMaxY.Should().Be(3220000);
    }

    private static SpatialFilter InvokeParseBboxFilter(string bbox, MetadataV2Object resource)
    {
        var parts = Wfs20Handler.SplitBbox(bbox);
        return Wfs20Handler.CreateBboxFilter(
            parts,
            Wfs20Handler.ResolveBboxCrs(parts, resource.ReadSrid() ?? 4326),
            wfsVersion: null);
    }

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res.wfs-layer", Name = "wfs-layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Point,
                SpatialReference = MetadataV2SpatialReference.Wgs84
            }
        };
}
