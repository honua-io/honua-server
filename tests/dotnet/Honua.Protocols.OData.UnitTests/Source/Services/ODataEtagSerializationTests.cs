// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Xunit;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "ETag")]
public sealed class ODataEtagSerializationTests
{
    private static readonly WKBWriter WkbWriter = new();

    [UnitTest]
    public void FeatureVersionToken_IsKeyOrderIndependent_AndAotSafe()
    {
        var geometry = PointWkb(0.0, 0.0);
        var first = Feature.Create(
            1L,
            geometry,
            ImmutableDictionary<string, object?>.Empty
                .Add("Name", "Wailuku")
                .Add("Acres", 12.5)
                .Add("Active", true));
        var second = Feature.Create(
            1L,
            geometry,
            ImmutableDictionary<string, object?>.Empty
                .Add("Active", true)
                .Add("Acres", 12.5)
                .Add("Name", "Wailuku"));

        Assert.Equal(FeatureVersionToken.Compute(first), FeatureVersionToken.Compute(second));
    }

    [UnitTest]
    public void FeatureVersionToken_GeometryChange_ChangesToken()
    {
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("Name", "Wailuku")
            .Add("Acres", 12.5);
        var original = Feature.Create(1L, PointWkb(0.0, 0.0), attributes);
        var moved = Feature.Create(1L, PointWkb(1.0, 2.0), attributes);

        Assert.NotEqual(FeatureVersionToken.Compute(original), FeatureVersionToken.Compute(moved));
    }

    [UnitTest]
    public void SetODataHeaders_NormalizesStrongAndWeakEntityTags()
    {
        var token = FeatureVersionToken.Compute(Feature.Create(
            1L,
            PointWkb(0.0, 0.0),
            ImmutableDictionary<string, object?>.Empty.Add("Name", "Wailuku")));

        var strongContext = new DefaultHttpContext();
        ODataUtilityService.SetODataHeaders(strongContext, token);
        Assert.Equal(token, strongContext.Response.Headers.ETag.ToString());

        var unquotedContext = new DefaultHttpContext();
        ODataUtilityService.SetODataHeaders(unquotedContext, token.Trim('"'));
        Assert.Equal(token, unquotedContext.Response.Headers.ETag.ToString());

        var weakContext = new DefaultHttpContext();
        ODataUtilityService.SetODataHeaders(weakContext, $"W/{token}");
        Assert.Equal($"W/{token}", weakContext.Response.Headers.ETag.ToString());
    }

    private static byte[] PointWkb(double x, double y) => WkbWriter.Write(new Point(x, y));
}
