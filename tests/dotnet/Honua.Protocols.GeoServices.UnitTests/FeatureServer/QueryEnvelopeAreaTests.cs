// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class QueryEnvelopeAreaTests
{
    private const double WebMercatorRadiusMeters = 6378137.0;

    private const string StatePlaneCaliforniaZone6FeetWkt =
        "PROJCS[\"NAD83 / California zone 6 (ftUS)\",GEOGCS[\"NAD83\",DATUM[\"North_American_Datum_1983\"," +
        "SPHEROID[\"GRS 1980\",6378137,298.257222101]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]," +
        "PROJECTION[\"Lambert_Conformal_Conic_2SP\"],UNIT[\"US survey foot\",0.304800609601219]]";

    private const double SuggestedOperatorLimitSqKm = 100_000_000;

    private static readonly Dictionary<string, QueryEnvelope> _nationalExtents = new()
    {
        ["Colorado"] = new QueryEnvelope { MinX = -109.06, MinY = 36.99, MaxX = -102.04, MaxY = 41.00 },
        ["Contiguous United States"] = new QueryEnvelope { MinX = -125.0, MinY = 24.0, MaxX = -66.0, MaxY = 50.0 },
        ["United States with Alaska and Hawaii"] = new QueryEnvelope { MinX = -180.0, MinY = 18.0, MaxX = -66.0, MaxY = 72.0 },
        ["Canada"] = new QueryEnvelope { MinX = -141.0, MinY = 41.7, MaxX = -52.0, MaxY = 83.0 },
    };

    public static TheoryData<string> NationalExtents
    {
        get
        {
            var regions = new TheoryData<string>();
            foreach (var region in _nationalExtents.Keys)
            {
                regions.Add(region);
            }

            return regions;
        }
    }

    [UnitTheory]
    [MemberData(nameof(NationalExtents))]
    public void SuggestedOperatorLimit_GeographicStateAndNationalEnvelopes_AreAdmitted(string region)
    {
        var area = QueryEnvelopeArea.AreaSqKm(_nationalExtents[region], SpatialReference.WGS84);

        area.Should().BeLessThanOrEqualTo(SuggestedOperatorLimitSqKm, region);
    }

    [UnitTheory]
    [MemberData(nameof(NationalExtents))]
    public void SuggestedOperatorLimit_WebMercatorStateAndNationalEnvelopes_AreAdmitted(string region)
    {
        var area = QueryEnvelopeArea.AreaSqKm(ToMercator(_nationalExtents[region]), SpatialReference.WebMercator);

        area.Should().BeLessThanOrEqualTo(SuggestedOperatorLimitSqKm, region);
    }

    [UnitTest]
    public void DefaultLimit_IsOff()
    {
        new LimitsOptions().Query.MaxBboxAreaSqKm.Should().Be(0);
    }

    [UnitTest]
    public void SuggestedOperatorLimit_WholeWorldEnvelope_IsRejected()
    {
        var area = QueryEnvelopeArea.AreaSqKm(new QueryEnvelope { MinX = -180, MinY = -90, MaxX = 180, MaxY = 90 }, SpatialReference.WGS84);

        area.Should().BeGreaterThan(SuggestedOperatorLimitSqKm);
    }

    [UnitTest]
    public void AreaSqKm_WebMercatorEnvelope_MatchesGroundAreaOfTheSameGeographicEnvelope()
    {
        var geographic = QueryEnvelopeArea.AreaSqKm(new QueryEnvelope { MinX = -109.06, MinY = 36.99, MaxX = -102.04, MaxY = 41.00 }, SpatialReference.WGS84);
        var mercator = ToMercator(new QueryEnvelope { MinX = -109.06, MinY = 36.99, MaxX = -102.04, MaxY = 41.00 });

        var area = QueryEnvelopeArea.AreaSqKm(mercator, SpatialReference.WebMercator);

        area.Should().BeApproximately(geographic!.Value, 1.0);
    }

    [UnitTest]
    public void AreaSqKm_ProjectedCrsInUsSurveyFeet_UsesTheLinearUnitFromItsDefinition()
    {
        var statePlane = SpatialReference.Create(2230, latestWkid: null, vcsWkid: null, latestVcsWkid: null, StatePlaneCaliforniaZone6FeetWkt);

        var area = QueryEnvelopeArea.AreaSqKm(new QueryEnvelope { MinX = 6250000, MinY = 1850000, MaxX = 6260000, MaxY = 1860000 }, statePlane);

        area.Should().BeApproximately(9.2903, 0.001);
    }

    [UnitTest]
    public void AreaSqKm_ProjectedCrsWithoutDefinition_IsUnknown()
    {
        var area = QueryEnvelopeArea.AreaSqKm(new QueryEnvelope { MinX = 0, MinY = 0, MaxX = 1000, MaxY = 1000 }, SpatialReference.Create(2230));

        area.Should().BeNull();
    }

    private static QueryEnvelope ToMercator(QueryEnvelope geographic)
        => new QueryEnvelope
        {
            MinX = ToMercatorX(geographic.MinX),
            MinY = ToMercatorY(geographic.MinY),
            MaxX = ToMercatorX(geographic.MaxX),
            MaxY = ToMercatorY(geographic.MaxY),
        };

    private static double ToMercatorX(double longitude) => longitude * Math.PI / 180.0 * WebMercatorRadiusMeters;

    private static double ToMercatorY(double latitude)
        => Math.Log(Math.Tan(Math.PI / 4 + latitude * Math.PI / 360.0)) * WebMercatorRadiusMeters;
}
