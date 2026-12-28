// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Crs;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.Crs;

public sealed class CrsLinearUnitFactorTests
{
    [UnitTest]
    public void Resolve_HarnFootWktOutsideTheSridTable_ReturnsUsSurveyFoot()
    {
        // EPSG:2866 is NAD83(HARN) / Arizona East (ftUS). The static SRID switch
        // covers 2867-2885 and leaves 2866 as metres.
        const string wkt =
            """PROJCS["NAD83(HARN) / Arizona East (ftUS)",GEOGCS["NAD83(HARN)",DATUM["NAD83_High_Accuracy_Reference_Network",SPHEROID["GRS 1980",6378137,298.257222101]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433]],PROJECTION["Transverse_Mercator"],PARAMETER["latitude_of_origin",31],UNIT["US survey foot",0.3048006096012192],AUTHORITY["EPSG","2866"]]""";

        var factor = CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic: false);

        factor.Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
    }

    [UnitTest]
    public void Resolve_ToMeter_WinsOverUnitsAndWkt()
    {
        const string proj4 = "+proj=tmerc +to_meter=0.3048006096012192 +units=m";
        const string wkt = """PROJCS["x",UNIT["metre",1]]""";

        var factor = CrsLinearUnitFactor.Resolve(proj4, wkt, isGeographic: false);

        factor.Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
    }

    [UnitTest]
    public void Resolve_UsFtUnits_ReturnsSurveyFoot()
    {
        var factor = CrsLinearUnitFactor.Resolve("+proj=tmerc +units=us-ft", wkt: null, isGeographic: false);

        factor.Should().Be(CrsLinearUnitFactor.UsSurveyFootMeters);
    }

    [UnitTest]
    public void Resolve_GeographicWkt_ReturnsDegreeFactor()
    {
        const string wkt =
            """GEOGCS["WGS 84",DATUM["WGS_1984",SPHEROID["WGS 84",6378137,298.257223563]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433],AUTHORITY["EPSG","4326"]]""";

        var factor = CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic: true);

        factor.Should().BeApproximately(Math.PI / 180d, 1e-12);
    }

    [UnitTest]
    public void Resolve_Wkt2Projected_UsesLengthUnitNotTheDatumEllipsoid()
    {
        const string wkt =
            """PROJCRS["x",BASEGEOGCRS["WGS 84",ELLIPSOID["WGS 84",6378137,298.257223563],ANGLEUNIT["degree",0.0174532925199433]],CS[Cartesian,2],LENGTHUNIT["US survey foot",0.3048006096012192]]""";

        var factor = CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic: false);

        factor.Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
    }

    [UnitTest]
    public void Resolve_Wkt2ProjectedWithoutLengthUnit_IgnoresTheBaseAngleUnit()
    {
        const string wkt =
            """PROJCRS["x",BASEGEOGCRS["WGS 84",ELLIPSOID["WGS 84",6378137,298.257223563],ANGLEUNIT["degree",0.0174532925199433]],CS[Cartesian,2]]""";

        var factor = CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic: false);

        factor.Should().Be(1d);
    }

    [UnitTest]
    public void Resolve_Wkt2GeographicWithEllipsoidLengthUnit_ReturnsTheAngleUnit()
    {
        const string wkt =
            """GEOGCRS["WGS 84",DATUM["World Geodetic System 1984",ELLIPSOID["WGS 84",6378137,298.257223563,LENGTHUNIT["metre",1]]],CS[ellipsoidal,2],AXIS["latitude",north],AXIS["longitude",east],ANGLEUNIT["degree",0.0174532925199433]]""";

        var factor = CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic: true);

        factor.Should().BeApproximately(Math.PI / 180d, 1e-12);
    }

    [UnitTest]
    public void LinearUnitFromWkt_Wkt2ProjectedWithoutLengthUnit_ReportsTheUnitUnknown()
    {
        const string wkt =
            """PROJCRS["x",BASEGEOGCRS["WGS 84",ELLIPSOID["WGS 84",6378137,298.257223563],ANGLEUNIT["degree",0.0174532925199433]],CS[Cartesian,2]]""";

        CrsLinearUnitFactor.LinearUnitFromWkt(wkt).Should().BeNull();
    }

    [UnitTest]
    public void LinearUnitFromWkt_Wkt1ProjectedFoot_ReturnsTheLastLinearUnit()
    {
        const string wkt =
            """PROJCS["x",GEOGCS["NAD83",DATUM["NAD83",SPHEROID["GRS 1980",6378137,298.257222101]],UNIT["degree",0.0174532925199433]],PROJECTION["Lambert_Conformal_Conic_2SP"],UNIT["US survey foot",0.3048006096012192]]""";

        CrsLinearUnitFactor.LinearUnitFromWkt(wkt).Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
    }

    [UnitTheory]
    [InlineData("""GEOGCRS["NTF (Paris)",DATUM["Nouvelle Triangulation Francaise",ELLIPSOID["Clarke 1880 (IGN)",6378249.2,293.4660212936269,LENGTHUNIT["metre",1]]],PRIMEM["Paris",2.5969213,ANGLEUNIT["grad",0.015707963267948967]],CS[ellipsoidal,2],AXIS["latitude",north],AXIS["longitude",east],ANGLEUNIT["grad",0.015707963267948967]]""", 0.015707963267948967)]
    [InlineData("""GEOGRAPHICCRS["WGS 84",DATUM["World Geodetic System 1984",ELLIPSOID["WGS 84",6378137,298.257223563,LENGTHUNIT["metre",1]]],CS[ellipsoidal,2],AXIS["latitude",north],AXIS["longitude",east],ANGLEUNIT["degree",0.0174532925199433]]""", 0.0174532925199433)]
    [InlineData("""GEODCRS["WGS 84",DATUM["World Geodetic System 1984",ELLIPSOID["WGS 84",6378137,298.257223563,LENGTHUNIT["metre",1]]],CS[ellipsoidal,2],AXIS["latitude",north],AXIS["longitude",east],ANGLEUNIT["degree",0.0174532925199433]]""", 0.0174532925199433)]
    public void LinearUnitFromWkt_Wkt2GeographicWithAngleUnit_ReturnsAngleUnit(string wkt, double expectedFactor)
    {
        CrsLinearUnitFactor.LinearUnitFromWkt(wkt).Should().BeApproximately(expectedFactor, 1e-15);
        CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic: true).Should().BeApproximately(expectedFactor, 1e-15);
    }

    [UnitTest]
    public void Resolve_CompoundCrsWithFootHorizontalAndMeterVertical_ExtractsHorizontalUnit()
    {
        const string wkt1Compound =
            """COMPD_CS["NAD83 / New York Long Island (ftUS) + NAVD88 height",PROJCS["NAD83 / New York Long Island (ftUS)",GEOGCS["NAD83",DATUM["North_American_Datum_1983",SPHEROID["GRS 1980",6378137,298.257222101]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433]],PROJECTION["Lambert_Conformal_Conic_2SP"],UNIT["US survey foot",0.3048006096012192]],VERT_CS["NAVD88 height",VERT_DATUM["North American Vertical Datum 1988",2005],UNIT["metre",1]]]""";
        const string wkt2Compound =
            """COMPOUNDCRS["NAD83 / New York Long Island (ftUS) + NAVD88 height",PROJCRS["NAD83 / New York Long Island (ftUS)",BASEGEOGCRS["NAD83",DATUM["North American Datum 1983",ELLIPSOID["GRS 1980",6378137,298.257222101,LENGTHUNIT["metre",1]]]],CONVERSION["SPCS83",METHOD["Lambert Conic Conformal (2SP)"]],CS[Cartesian,2],LENGTHUNIT["US survey foot",0.3048006096012192]],VERTCRS["NAVD88 height",VDATUM["North American Vertical Datum 1988"],CS[vertical,1],LENGTHUNIT["metre",1]]]""";

        CrsLinearUnitFactor.LinearUnitFromWkt(wkt1Compound).Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
        CrsLinearUnitFactor.Resolve(proj4Text: null, wkt1Compound, isGeographic: false).Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
        CrsLinearUnitFactor.LinearUnitFromWkt(wkt2Compound).Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
        CrsLinearUnitFactor.Resolve(proj4Text: null, wkt2Compound, isGeographic: false).Should().BeApproximately(CrsLinearUnitFactor.UsSurveyFootMeters, 1e-15);
    }

    [UnitTest]
    public void LinearUnitFromWkt_Wkt2ProjectedWithoutOuterLengthUnit_IgnoresBaseEllipsoidLengthUnit()
    {
        const string wkt =
            """PROJECTEDCRS["x",BASEGEOGCRS["WGS 84",DATUM["World Geodetic System 1984",ELLIPSOID["WGS 84",6378137,298.257223563,LENGTHUNIT["metre",1]]],ANGLEUNIT["degree",0.0174532925199433]],CS[Cartesian,2]]""";

        CrsLinearUnitFactor.LinearUnitFromWkt(wkt).Should().BeNull();
    }

    [UnitTheory]
    [InlineData(3089, 1200d / 3937d)]
    [InlineData(3365, 1200d / 3937d)]
    [InlineData(3417, 1200d / 3937d)]
    [InlineData(3465, 1d)]
    [InlineData(3466, 1d)]
    [InlineData(2281, 0.3048d)]
    [InlineData(2867, 0.3048d)]
    [InlineData(3432, 1200d / 3937d)]
    [InlineData(3857, 1d)]
    [InlineData(900913, 1d)]
    public void ResolveLinearUnitToMeters_KnownProjectedEpsgCodes_ReturnsAuthoritativeFactor(int srid, double expected)
    {
        CrsLinearUnitFactor.ResolveLinearUnitToMeters(srid).Should().BeApproximately(expected, 1e-15);
        CrsLinearUnitFactor.LinearUnitToMeters(srid).Should().BeApproximately(expected, 1e-15);
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(4326)]
    [InlineData(999999)]
    public void ResolveLinearUnitToMeters_UnknownOrGeographicCode_ReturnsNull(int srid)
    {
        CrsLinearUnitFactor.ResolveLinearUnitToMeters(srid).Should().BeNull();
    }
}
