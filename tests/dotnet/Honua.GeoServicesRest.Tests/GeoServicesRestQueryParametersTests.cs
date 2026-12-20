// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.GeoServicesRest.Tests;

public class GeoServicesRestQueryParametersTests
{
    private const string ServiceUrl = "https://services.arcgis.com/org/arcgis/rest/services/parcels/FeatureServer";

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_EncodesWherePagingAndOutFields()
    {
        var query = new FeatureQuery
        {
            Where = "STATE = 'WA'",
            OutFields = ["objectid", "name"],
            Offset = 40,
            Limit = 20,
            OutputSrid = 3857
        };

        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token: null);

        Assert.Contains("/0/query?f=json", url, StringComparison.Ordinal);
        Assert.Contains("where=" + Uri.EscapeDataString("STATE = 'WA'"), url, StringComparison.Ordinal);
        Assert.Contains("outFields=" + Uri.EscapeDataString("objectid,name"), url, StringComparison.Ordinal);
        Assert.Contains("returnGeometry=true", url, StringComparison.Ordinal);
        Assert.Contains("outSR=3857", url, StringComparison.Ordinal);
        Assert.Contains("resultOffset=40", url, StringComparison.Ordinal);
        Assert.Contains("resultRecordCount=20", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_StacCandidateInWhere_ForwardsPredicate()
    {
        const string where = "stac_id IN ('first', 'second')";

        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(
            ServiceUrl, 0, new FeatureQuery { Where = where }, token: null);

        Assert.Contains("where=" + Uri.EscapeDataString(where), url, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlFilter", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_EmptyWhereDefaultsToOneEqualsOne()
    {
        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 1, new FeatureQuery(), token: null);

        Assert.Contains("where=" + Uri.EscapeDataString("1=1"), url, StringComparison.Ordinal);
        Assert.Contains("outFields=" + Uri.EscapeDataString("*"), url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_DoesNotPlaceTokenInUrl()
    {
        // The API token must never appear in the URL query string (it would leak
        // into logs/referrers). It is delivered via the X-GSR-Authorization header
        // produced by BuildAuthorizationHeader instead.
        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 1, new FeatureQuery(), token: "abc-123");

        Assert.DoesNotContain("token=", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_DistinctValues_DisablesGeometry()
    {
        var query = new FeatureQuery
        {
            Distinct = true,
            OutFields = ["category"]
        };

        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token: null);

        Assert.Contains("returnDistinctValues=true", url, StringComparison.Ordinal);
        Assert.Contains("returnGeometry=false", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void AllGeoServicesUrls_DoesNotPlaceTokenInUrl()
    {
        const string token = "abc-123";
        var query = new FeatureQuery { Where = "1=1" };
        var urls = new[]
        {
            GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token),
            GeoServicesRestQueryParameters.BuildCountUrl(ServiceUrl, 0, query, token),
            GeoServicesRestQueryParameters.BuildExtentUrl(ServiceUrl, 0, query, token),
            GeoServicesRestQueryParameters.BuildObjectIdsUrl(ServiceUrl, 0, query, token),
            GeoServicesRestQueryParameters.BuildLayerMetadataUrl(ServiceUrl, 0, token)
        };

        foreach (var url in urls)
        {
            Assert.DoesNotContain(token, url, StringComparison.Ordinal);
            Assert.DoesNotContain("token=", url, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildAuthorizationHeader_CarriesTokenAsBearer()
    {
        Assert.Equal("Bearer abc-123", GeoServicesRestQueryParameters.BuildAuthorizationHeader("abc-123"));
        Assert.Null(GeoServicesRestQueryParameters.BuildAuthorizationHeader(null));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_EnvelopeSpatialFilter_EmitsEnvelopeGeometryAndIntersectsRel()
    {
        var spatial = SpatialFilter.Create(
            geometry: [],
            spatialRelationship: SpatialRelationship.EnvelopeIntersects,
            srid: 4326,
            isSimpleEnvelope: true,
            allowEnvelopeOnly: true,
            envelopeMinX: -10,
            envelopeMinY: -20,
            envelopeMaxX: 30,
            envelopeMaxY: 40);
        var query = new FeatureQuery { SpatialFilter = spatial };

        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token: null);

        Assert.Contains("geometry=" + Uri.EscapeDataString("-10,-20,30,40"), url, StringComparison.Ordinal);
        Assert.Contains("geometryType=" + Uri.EscapeDataString("esriGeometryEnvelope"), url, StringComparison.Ordinal);
        Assert.Contains("spatialRel=" + Uri.EscapeDataString("esriSpatialRelEnvelopeIntersects"), url, StringComparison.Ordinal);
        Assert.Contains("inSR=4326", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_OrderBy_EmitsAscDescClauses()
    {
        var query = new FeatureQuery
        {
            OrderBy = [OrderByClause.Asc("name"), OrderByClause.Desc("created")]
        };

        var url = GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token: null);

        Assert.Contains("orderByFields=" + Uri.EscapeDataString("name ASC,created DESC"), url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildCountUrl_ReturnsCountOnlyParameter()
    {
        var url = GeoServicesRestQueryParameters.BuildCountUrl(ServiceUrl, 0, FeatureQuery.WithWhere("X=1"), token: null);

        Assert.Contains("returnCountOnly=true", url, StringComparison.Ordinal);
        Assert.Contains("where=" + Uri.EscapeDataString("X=1"), url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildExtentUrl_ReturnsExtentOnlyParameter()
    {
        var url = GeoServicesRestQueryParameters.BuildExtentUrl(ServiceUrl, 0, new FeatureQuery { OutputSrid = 3857 }, token: null);

        Assert.Contains("returnExtentOnly=true", url, StringComparison.Ordinal);
        Assert.Contains("outSR=3857", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsUrl_ReturnsIdsOnlyParameter()
    {
        var url = GeoServicesRestQueryParameters.BuildObjectIdsUrl(ServiceUrl, 0, new FeatureQuery(), token: null);

        Assert.Contains("returnIdsOnly=true", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildObjectIdsUrl_NeverRequestsGeometry()
    {
        // The ids-only read must tell the upstream not to send geometry.
        var url = GeoServicesRestQueryParameters.BuildObjectIdsUrl(ServiceUrl, 0, new FeatureQuery { Limit = 10 }, token: null);

        Assert.Contains("returnGeometry=false", url, StringComparison.Ordinal);
        Assert.DoesNotContain("returnGeometry=true", url, StringComparison.Ordinal);
        Assert.DoesNotContain("outFields=", url, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildLayerMetadataUrl_TargetsLayerRootJson()
    {
        var url = GeoServicesRestQueryParameters.BuildLayerMetadataUrl(ServiceUrl, 3, token: null);

        Assert.Equal(ServiceUrl + "/3?f=json", url);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureQueryUrl_SimpleEnvelopeWithMissingBound_ThrowsNotSupportedException()
    {
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                geometry: [1],
                spatialRelationship: SpatialRelationship.Intersects,
                isSimpleEnvelope: true,
                envelopeMinX: 0,
                envelopeMinY: 0,
                envelopeMaxX: null,
                envelopeMaxY: 10)
        };

        Assert.Throws<NotSupportedException>(() =>
            GeoServicesRestQueryParameters.BuildFeatureQueryUrl(ServiceUrl, 0, query, token: null));
    }
}
