// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Bim;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Scene.Bim;

public sealed class CityGmlReaderTests
{
    [UnitTest]
    public void Read_SingleBuilding_ParsesHierarchyAndAttributes()
    {
        var model = CityGmlReader.Read(CityGmlFixtures.SingleBuilding());

        model.SourceCrs.Should().Be("urn:ogc:def:crs:EPSG::4326");
        model.Buildings.Should().HaveCount(1);

        var building = model.Buildings[0];
        building.Id.Should().Be("BLDG_1");
        building.Name.Should().Be("Test Tower");
        building.StoreysAboveGround.Should().Be(3);
        building.Attributes.Should().ContainKey("usage").WhoseValue.Should().Be("office");

        building.Storeys.Should().HaveCount(1);
        var storey = building.Storeys[0];
        storey.Surfaces.Should().HaveCount(4);
        storey.Surfaces.Select(s => s.SurfaceType).Should()
            .ContainInOrder("GroundSurface", "RoofSurface", "WallSurface", "WallSurface");
    }

    [UnitTest]
    public void Read_GroundSurface_MapsToStructuralDiscipline()
    {
        var model = CityGmlReader.Read(CityGmlFixtures.SingleBuilding());
        var surfaces = model.Buildings[0].Storeys[0].Surfaces;

        var ground = surfaces.Single(s => s.SurfaceType == "GroundSurface");
        ground.Discipline.Should().Be("Structural");

        var walls = surfaces.Where(s => s.SurfaceType == "WallSurface");
        walls.Should().OnlyContain(s => s.Discipline == "Architectural");
    }

    [UnitTest]
    public void Read_SurfaceLevelGenericAttribute_IsParsed()
    {
        var model = CityGmlReader.Read(CityGmlFixtures.SingleBuilding());
        var roof = model.Buildings[0].Storeys[0].Surfaces.Single(s => s.SurfaceType == "RoofSurface");

        roof.Attributes.Should().ContainKey("material").WhoseValue.Should().Be("concrete");
    }

    [UnitTest]
    public void Read_PosListRing_DecodesEveryVertex()
    {
        var model = CityGmlReader.Read(CityGmlFixtures.SingleBuilding());
        var ground = model.Buildings[0].Storeys[0].Surfaces.Single(s => s.SurfaceType == "GroundSurface");

        // The closed ring has 5 posList tuples; the reader keeps them verbatim.
        ground.Ring.Should().HaveCount(5);
        ground.Ring[0].Should().Be(new CityGmlVertex(0.0, 0.0, 0.0));
        ground.Ring[2].Should().Be(new CityGmlVertex(0.001, 0.001, 0.0));
    }

    [UnitTest]
    public void Read_GmlPosEncoding_ParsesIndividualPositions()
    {
        var model = CityGmlReader.Read(CityGmlFixtures.GmlPosEncoding());
        var ground = model.Buildings[0].Storeys[0].Surfaces.Single();

        ground.Ring.Should().HaveCount(4);
        ground.Ring[1].Should().Be(new CityGmlVertex(0.002, 0.0, 0.0));
    }

    [UnitTest]
    public void Read_BuildingWithoutGmlId_ProducesDeterministicIdAcrossReads()
    {
        var first = CityGmlReader.Read(CityGmlFixtures.BuildingWithoutId());
        var second = CityGmlReader.Read(CityGmlFixtures.BuildingWithoutId());

        // The synthetic fallback id must be document-order deterministic (not a
        // random Guid), so two independent reads of the same input yield the
        // same building id and the same synthesised storey id.
        first.Buildings.Should().HaveCount(1);
        first.Buildings[0].Id.Should().Be("building-0");
        first.Buildings[0].Id.Should().Be(second.Buildings[0].Id);
        first.Buildings[0].Storeys[0].Id.Should().Be(second.Buildings[0].Storeys[0].Id);
        first.Buildings[0].Storeys[0].Id.Should().Be("building-0-storey-1");
    }

    [UnitTest]
    public void Read_NoBuildings_Throws()
    {
        var act = () => CityGmlReader.Read(CityGmlFixtures.NoBuildings());

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_MalformedXml_Throws()
    {
        var act = () => CityGmlReader.Read("<not-closed"u8.ToArray());

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_DocumentWithDtdEntityExpansion_ThrowsAndDoesNotExpand()
    {
        // The reader hardens the parse with DtdProcessing.Prohibit AND
        // MaxCharactersFromEntities = 0, so a "billion laughs"-style entity
        // expansion (and any DTD) is rejected with the stable
        // CityGmlFormatException rather than being expanded into memory.
        const string entityBomb =
            "<?xml version=\"1.0\"?>" +
            "<!DOCTYPE root [" +
            "<!ENTITY a \"aaaaaaaaaa\">" +
            "<!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">" +
            "]>" +
            "<root>&b;</root>";

        var act = () => CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(entityBomb));

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_DeeplyNestedDocument_ThrowsAndDoesNotStackOverflow()
    {
        // A deeply-nested but well-formed document would make XDocument.Load
        // recurse until it StackOverflows (an uncatchable, process-killing
        // failure). The reader bounds depth with a streaming pre-scan BEFORE
        // materialization, so a pathological document is rejected with the
        // stable CityGmlFormatException instead of crashing the process.
        const int depth = 5000; // far beyond the 256-level cap.
        var builder = new System.Text.StringBuilder("<?xml version=\"1.0\"?>");
        for (var i = 0; i < depth; i++)
        {
            builder.Append("<n>");
        }
        for (var i = 0; i < depth; i++)
        {
            builder.Append("</n>");
        }

        var act = () => CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(builder.ToString()));

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_OversizedStream_RejectedBeforeFullMaterialization()
    {
        // The stream overload must bound how much it buffers: an oversized stream
        // is rejected with the stable CityGmlFormatException DURING the copy,
        // instead of being fully materialized into managed memory before the
        // parser-level character cap could ever apply. The stream lazily produces
        // bytes (it never allocates its full length), and it records how many bytes
        // the reader pulled so we can assert the copy stopped near the 256 MiB cap
        // rather than running away unbounded.
        var stream = new EndlessByteStream();

        var act = () => CityGmlReader.Read(stream);

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");

        // The reader stopped within one chunk of the 256 MiB byte cap; it did not
        // keep pulling bytes forever from the endless stream.
        const long cap = 256L * 1024 * 1024;
        stream.BytesServed.Should().BeLessThanOrEqualTo(cap + (256 * 1024),
            "the bounded copy must stop just past the byte cap, not buffer the whole stream.");
    }

    [UnitTest]
    public void Read_NonFinitePosListCoordinate_ThrowsCityGmlFormatException()
    {
        var xml = System.Text.Encoding.UTF8.GetString(CityGmlFixtures.SingleBuilding())
            .Replace("0.0 0.0 0.0 0.001 0.0 0.0", "NaN 0.0 0.0 0.001 0.0 0.0", StringComparison.Ordinal);

        var act = () => CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_NonFiniteElevationInPosList_ThrowsCityGmlFormatException()
    {
        var xml = System.Text.Encoding.UTF8.GetString(CityGmlFixtures.SingleBuilding())
            .Replace("0.0 0.0 0.0 0.001 0.0 0.0", "0.0 0.0 Infinity 0.001 0.0 0.0", StringComparison.Ordinal);

        var act = () => CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_NonFinitePosCoordinate_ThrowsCityGmlFormatException()
    {
        var xml = System.Text.Encoding.UTF8.GetString(CityGmlFixtures.GmlPosEncoding())
            .Replace("<gml:pos>0.002 0.0 0.0</gml:pos>", "<gml:pos>-Infinity 0.0 0.0</gml:pos>", StringComparison.Ordinal);

        var act = () => CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));

        act.Should().Throw<CityGmlFormatException>()
            .Which.Code.Should().Be("SCENE_MODEL_ASSET_INVALID");
    }

    [UnitTest]
    public void Read_SolidOnlyBuilding_ImportsHighestLodSolidSurfaces()
    {
        const string xml = """
<?xml version="1.0" encoding="UTF-8"?>
<core:CityModel
    xmlns:core="http://www.opengis.net/citygml/2.0"
    xmlns:bldg="http://www.opengis.net/citygml/building/2.0"
    xmlns:gml="http://www.opengis.net/gml">
  <core:cityObjectMember>
    <bldg:Building gml:id="SOLID_1">
      <bldg:lod1Solid>
        <gml:Solid><gml:exterior><gml:CompositeSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
          <gml:posList srsDimension="3">0 0 0 1 0 0 1 1 0 0 0 0</gml:posList>
        </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:CompositeSurface></gml:exterior></gml:Solid>
      </bldg:lod1Solid>
      <bldg:lod2Solid>
        <gml:Solid><gml:exterior><gml:CompositeSurface>
          <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension="3">0 0 5 2 0 5 2 2 5 0 0 5</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
          <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
            <gml:posList srsDimension="3">0 0 10 2 0 10 2 2 10 0 0 10</gml:posList>
          </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
        </gml:CompositeSurface></gml:exterior></gml:Solid>
      </bldg:lod2Solid>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>
""";
        var model = CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));

        model.Buildings.Should().ContainSingle();
        var surfaces = model.Buildings[0].Storeys[0].Surfaces;
        surfaces.Should().HaveCount(2);
        surfaces.Should().OnlyContain(s => s.SurfaceType == "SolidSurface");
        surfaces.Should().OnlyContain(s => s.Ring[0].Z >= 5.0);
    }

    private const string WallWithOpeningsXml = """
<?xml version="1.0" encoding="UTF-8"?>
<core:CityModel
    xmlns:core="http://www.opengis.net/citygml/2.0"
    xmlns:bldg="http://www.opengis.net/citygml/building/2.0"
    xmlns:gml="http://www.opengis.net/gml">
  <core:cityObjectMember>
    <bldg:Building gml:id="OPEN_1">
      <bldg:boundedBy>
        <bldg:WallSurface gml:id="WALL_OPEN">
          <bldg:lod3MultiSurface>
            <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
              <gml:posList srsDimension="3">0 0 0 10 0 0 10 0 10 0 0 0</gml:posList>
            </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
          </bldg:lod3MultiSurface>
          <bldg:opening>
            <bldg:Window gml:id="WIN_1">
              <bldg:lod3MultiSurface>
                <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
                  <gml:posList srsDimension="3">1 0 3 2 0 3 2 0 4 1 0 3</gml:posList>
                </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
              </bldg:lod3MultiSurface>
            </bldg:Window>
          </bldg:opening>
          <bldg:opening>
            <bldg:Door gml:id="DOOR_1">
              <bldg:lod3MultiSurface>
                <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
                  <gml:posList srsDimension="3">4 0 0 5 0 0 5 0 2 4 0 0</gml:posList>
                </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
              </bldg:lod3MultiSurface>
            </bldg:Door>
          </bldg:opening>
        </bldg:WallSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>
""";

    [UnitTest]
    public void Read_WallWithWindowAndDoorOpenings_PreservesOpeningsSeparately()
    {
        var model = CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(WallWithOpeningsXml));
        var surfaces = model.Buildings[0].Storeys[0].Surfaces;

        surfaces.Select(s => s.SurfaceType).Should().BeEquivalentTo(["WallSurface", "Window", "Door"]);
        surfaces.Single(s => s.SurfaceType == "WallSurface").Id.Should().Be("WALL_OPEN");
        surfaces.Single(s => s.SurfaceType == "Window").Id.Should().Be("WIN_1");
        surfaces.Single(s => s.SurfaceType == "Door").Id.Should().Be("DOOR_1");
    }

    [UnitTest]
    public void Read_MultipleLodsOnSurface_KeepsOnlyHighestLod()
    {
        const string xml = """
<?xml version="1.0" encoding="UTF-8"?>
<core:CityModel
    xmlns:core="http://www.opengis.net/citygml/2.0"
    xmlns:bldg="http://www.opengis.net/citygml/building/2.0"
    xmlns:gml="http://www.opengis.net/gml">
  <core:cityObjectMember>
    <bldg:Building gml:id="LOD_1">
      <bldg:boundedBy>
        <bldg:WallSurface gml:id="WALL_MULTI">
          <bldg:lod1MultiSurface>
            <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
              <gml:posList srsDimension="3">0 0 0 1 0 0 1 0 1 0 0 0</gml:posList>
            </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
          </bldg:lod1MultiSurface>
          <bldg:lod2MultiSurface>
            <gml:MultiSurface><gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
              <gml:posList srsDimension="3">0 0 2 2 0 2 2 0 4 0 0 2</gml:posList>
            </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember></gml:MultiSurface>
          </bldg:lod2MultiSurface>
        </bldg:WallSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>
""";
        var model = CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));
        var surfaces = model.Buildings[0].Storeys[0].Surfaces;

        surfaces.Should().ContainSingle();
        surfaces[0].Ring[0].Z.Should().Be(2.0);
    }

    [UnitTest]
    public void Read_PolygonWithInteriorHole_PreservesInteriorRing()
    {
        const string xml = """
<?xml version="1.0" encoding="UTF-8"?>
<core:CityModel
    xmlns:core="http://www.opengis.net/citygml/2.0"
    xmlns:bldg="http://www.opengis.net/citygml/building/2.0"
    xmlns:gml="http://www.opengis.net/gml">
  <core:cityObjectMember>
    <bldg:Building gml:id="HOLE_1">
      <bldg:boundedBy>
        <bldg:RoofSurface gml:id="ROOF_WITH_COURTYARD">
          <bldg:lod2MultiSurface>
            <gml:MultiSurface>
              <gml:surfaceMember>
                <gml:Polygon>
                  <gml:exterior>
                    <gml:LinearRing>
                      <gml:posList srsDimension="3">0 0 10 10 0 10 10 10 10 0 10 10 0 0 10</gml:posList>
                    </gml:LinearRing>
                  </gml:exterior>
                  <gml:interior>
                    <gml:LinearRing>
                      <gml:posList srsDimension="3">3 3 10 3 7 10 7 7 10 7 3 10 3 3 10</gml:posList>
                    </gml:LinearRing>
                  </gml:interior>
                </gml:Polygon>
              </gml:surfaceMember>
            </gml:MultiSurface>
          </bldg:lod2MultiSurface>
        </bldg:RoofSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>
""";
        var model = CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));
        var surface = model.Buildings[0].Storeys[0].Surfaces.Should().ContainSingle().Subject;

        surface.Ring.Should().HaveCount(5);
        surface.InteriorRings.Should().ContainSingle();
        surface.InteriorRings[0].Should().HaveCount(5);
        surface.InteriorRings[0][0].Should().Be(new CityGmlVertex(3, 3, 10));
    }

    [UnitTheory]
    [InlineData("urn:ogc:def:crs:EPSG:6.11.2:4326")]
    [InlineData("https://www.opengis.net/def/crs/EPSG/0/4326")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/4979")]
    [InlineData("EPSG:4327")]
    [InlineData("urn:ogc:def:crs:EPSG::4327")]
    public void Read_GeometryOnlySrsName_DetectsLatitudeFirst(string srsName)
    {
        var model = ReadGeometrySrsModel(srsName);

        model.SourceCrs.Should().Be(srsName);
        model.LatitudeFirst.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("EPSG:4326")]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84")]
    public void Read_GeometryOnlySrsName_DetectsLongitudeFirst(string srsName)
    {
        var model = ReadGeometrySrsModel(srsName);

        model.SourceCrs.Should().Be(srsName);
        model.LatitudeFirst.Should().BeFalse();
    }

    private static Honua.Core.Features.Scene.Bim.CityGmlModel ReadGeometrySrsModel(string srsName)
    {
        var xml = $$"""
<?xml version="1.0" encoding="UTF-8"?>
<core:CityModel
    xmlns:core="http://www.opengis.net/citygml/2.0"
    xmlns:bldg="http://www.opengis.net/citygml/building/2.0"
    xmlns:gml="http://www.opengis.net/gml">
  <core:cityObjectMember>
    <bldg:Building gml:id="CRS_1">
      <bldg:boundedBy>
        <bldg:GroundSurface gml:id="GND_CRS">
          <bldg:lod1MultiSurface>
            <gml:MultiSurface srsName="{{srsName}}">
              <gml:surfaceMember><gml:Polygon><gml:exterior><gml:LinearRing>
                <gml:posList srsDimension="3">0 0 0 1 0 0 1 1 0 0 0 0</gml:posList>
              </gml:LinearRing></gml:exterior></gml:Polygon></gml:surfaceMember>
            </gml:MultiSurface>
          </bldg:lod1MultiSurface>
        </bldg:GroundSurface>
      </bldg:boundedBy>
    </bldg:Building>
  </core:cityObjectMember>
</core:CityModel>
""";
        return CityGmlReader.Read(System.Text.Encoding.UTF8.GetBytes(xml));
    }

    private sealed class EndlessByteStream : Stream
    {
        public long BytesServed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => BytesServed;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Serve a full chunk of 'a' (0x61) every call; never returns 0 so the
            // consumer must rely on its own bound to stop.
            Array.Fill(buffer, (byte)'a', offset, count);
            BytesServed += count;
            return count;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
