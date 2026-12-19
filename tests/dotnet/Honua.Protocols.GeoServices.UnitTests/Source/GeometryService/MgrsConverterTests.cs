// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Protocol(TestProtocols.GeometryService)]
public sealed class MgrsConverterTests
{
    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_WashingtonDc_ProducesZone18SBand()
    {
        // Washington, DC area: zone 18, latitude band S, 100km grid square "UJ".
        var mgrs = MgrsConverter.ToMgrs(longitude: -77.0739, latitude: 38.9587, precision: 5, addSpaces: true);

        mgrs.Should().StartWith("18S UJ ", "Washington DC falls in UTM zone 18, band S, grid square UJ");
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_WashingtonMonument_MatchesPublishedReferenceValue()
    {
        // The Washington Monument (38.8895°N, 77.0353°W) has a widely-published
        // MGRS reference value of "18S UJ 23478 06483" (NGA / GeoTrans). This anchors
        // the projection math to a known-good external value — but at 5-digit (1 m)
        // precision MGRS truncates, so a sub-meter difference between a series-based
        // Transverse Mercator and GeoTrans can tip the final easting/northing digit.
        // Assert the zone/band/grid-square exactly and the metre offsets within ±2 m.
        var mgrs = MgrsConverter.ToMgrs(longitude: -77.0353, latitude: 38.8895, precision: 5, addSpaces: true);

        var parts = mgrs.Split(' ');
        parts[0].Should().Be("18S");
        parts[1].Should().Be("UJ");
        int.Parse(parts[2], CultureInfo.InvariantCulture).Should().BeCloseTo(23478, 2);
        int.Parse(parts[3], CultureInfo.InvariantCulture).Should().BeCloseTo(6483, 2);
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_NoSpaces_ProducesCompactMgrsForm()
    {
        var withSpaces = MgrsConverter.ToMgrs(longitude: -77.0739, latitude: 38.9587, precision: 5, addSpaces: true);
        var compact = MgrsConverter.ToMgrs(longitude: -77.0739, latitude: 38.9587, precision: 5, addSpaces: false);

        compact.Should().Be(withSpaces.Replace(" ", string.Empty));
        compact.Should().NotContain(" ");
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_RoundingAndSpacingAreIndependent()
    {
        var pairs = Enumerable.Range(0, 100)
            .Select(index => -77.0353 + (index * 0.000001))
            .Select(longitude => new
            {
                Truncated = MgrsConverter.ToMgrs(longitude, 38.8895, precision: 5, addSpaces: true, rounding: false),
                Rounded = MgrsConverter.ToMgrs(longitude, 38.8895, precision: 5, addSpaces: true, rounding: true),
            })
            .ToArray();

        pairs.Should().OnlyContain(pair => pair.Rounded.Contains(' '));
        pairs.Should().Contain(pair => pair.Rounded != pair.Truncated,
            "rounding must affect coordinates whose next discarded digit is at least five");
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_OldStyleAndZoneOneModesChangeGridScheme()
    {
        var modern = MgrsConverter.ToMgrs(-77.0353, 38.8895, oldStyle: false);
        var old = MgrsConverter.ToMgrs(-77.0353, 38.8895, oldStyle: true);
        old.Should().NotBe(modern);

        var zoneOne = MgrsConverter.ToMgrs(180, 0, zoneOneAt180: true);
        zoneOne.Should().StartWith("1N");
        var decoded = MgrsConverter.FromMgrs(old, oldStyle: true);
        decoded.Longitude.Should().BeApproximately(-77.0353, 0.00003);
        decoded.Latitude.Should().BeApproximately(38.8895, 0.00002);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(-77.0739, 38.9587)]   // Washington, DC
    [InlineData(-122.4194, 37.7749)]  // San Francisco
    [InlineData(2.3522, 48.8566)]     // Paris
    [InlineData(151.2093, -33.8688)]  // Sydney (southern hemisphere)
    [InlineData(139.6917, 35.6895)]   // Tokyo
    [InlineData(15.2663, 0.3476)]     // Near equator (Libreville area), off any UTM zone boundary
    [Operation(Operations.FromGeoCoordinateString)]
    public void RoundTrip_ToMgrsThenFromMgrs_RecoversOriginalWithinOneMeter(double longitude, double latitude)
    {
        var mgrs = MgrsConverter.ToMgrs(longitude, latitude, precision: 5, addSpaces: true);
        var (recoveredLon, recoveredLat) = MgrsConverter.FromMgrs(mgrs);

        // 5-digit precision resolves to 1 meter; allow a small tolerance for the
        // truncation inherent in grid encoding (~0.00002 degrees ≈ 2 m).
        recoveredLat.Should().BeApproximately(latitude, 0.00002);
        recoveredLon.Should().BeApproximately(longitude, 0.00003);
    }

    [UnitTest]
    [Operation(Operations.FromGeoCoordinateString)]
    public void FromMgrs_AcceptsCompactAndSpacedForms_Equivalently()
    {
        var spaced = MgrsConverter.FromMgrs("18S UJ 22806 06998");
        var compact = MgrsConverter.FromMgrs("18SUJ2280606998");

        compact.Longitude.Should().BeApproximately(spaced.Longitude, 1e-9);
        compact.Latitude.Should().BeApproximately(spaced.Latitude, 1e-9);
    }

    [UnitTest]
    [Operation(Operations.FromGeoCoordinateString)]
    public void FromMgrs_KnownDcReference_DecodesToWashingtonDcArea()
    {
        // 18S UJ 22806 06998 is a widely-cited Washington, DC reference grid value.
        var (longitude, latitude) = MgrsConverter.FromMgrs("18S UJ 22806 06998");

        latitude.Should().BeApproximately(38.8895, 0.01);
        longitude.Should().BeApproximately(-77.0353, 0.01);
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_OutOfRangeLatitude_Throws()
    {
        var act = () => MgrsConverter.ToMgrs(longitude: 0, latitude: 89, precision: 5);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTheory]
    [InlineData(double.NaN, 38.0)]
    [InlineData(double.PositiveInfinity, 38.0)]
    [InlineData(double.NegativeInfinity, 38.0)]
    [InlineData(-77.0, double.NaN)]
    [InlineData(-77.0, double.PositiveInfinity)]
    [InlineData(-77.0, double.NegativeInfinity)]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_NonFiniteCoordinates_Throws(double longitude, double latitude)
    {
        var act = () => MgrsConverter.ToMgrs(longitude, latitude, precision: 5);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTheory]
    [InlineData(0.001, -71.999)]   // Southern edge & western zone boundary of Band D (Zone 31)
    [InlineData(5.999, -71.999)]   // Southern edge & eastern zone boundary of Band D (Zone 31)
    [InlineData(0.001, -39.999)]   // Southern edge & western zone boundary of Band H (Zone 31)
    [InlineData(0.001, -47.999)]   // Southern edge & western zone boundary of Band G (Zone 31)
    [Operation(Operations.FromGeoCoordinateString)]
    public void RoundTrip_SouthernHemisphereBandAndZoneCorner_DoesNotWrap2000Km(double longitude, double latitude)
    {
        var mgrs = MgrsConverter.ToMgrs(longitude, latitude, precision: 5, addSpaces: true);
        var (recoveredLon, recoveredLat) = MgrsConverter.FromMgrs(mgrs);

        recoveredLat.Should().BeApproximately(latitude, 0.0001,
            "points at the southern/zone-edge corner of a southern-hemisphere band must not jump +2,000 km");
        recoveredLon.Should().BeApproximately(longitude, 0.0001);
    }

    [UnitTest]
    [Operation(Operations.ToGeoCoordinateString)]
    public void ToMgrs_RoundingJustSouthOfEquator_ClampsNorthingWithinSouthernBandM()
    {
        // 11 cm south of the equator on the Zone 31 central meridian (3°E):
        // raw southern-hemisphere UTM northing is ~9,999,999.89 m. With rounding=true at 1 m
        // precision, rounding without clamping rolls over to 10,000,000 m (00000 in the next
        // 100 km square) while keeping band 'M'. Clamping keeps it at 99999 in band 'M'.
        var mgrs = MgrsConverter.ToMgrs(longitude: 3.0, latitude: -0.000001, precision: 5, addSpaces: true, rounding: true);

        mgrs.Should().StartWith("31M ");
        mgrs.Should().EndWith(" 99999");

        var (recoveredLon, recoveredLat) = MgrsConverter.FromMgrs(mgrs);
        recoveredLon.Should().BeApproximately(3.0, 0.0001);
        recoveredLat.Should().BeApproximately(-0.000001, 0.0001);
    }
}
