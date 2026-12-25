// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.NearestQuery)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_NearestFeaturesAtEqualDistances_PagesReachEachOnce()
    {
        var table = $"units_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (gid integer PRIMARY KEY, geom geometry(Point,4326));
            INSERT INTO public.{table} SELECT row, ST_SetSRID(ST_MakePoint(10, 20), 4326) FROM generate_series(40, 1, -1) AS row;
            """);
        var units = await PublishTableAsync(table, "gid");

        var ids = new List<int>();
        for (var offset = 0; offset < 40; offset += 10)
        {
            using var page = await QueryLayerAsync(
                units,
                "geometry=10,20&geometryType=esriGeometryPoint&inSR=4326&nearestCount=40&outFields=gid"
                + $"&returnGeometry=false&resultRecordCount=10&resultOffset={offset}");
            ids.AddRange(page.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetProperty("attributes").GetProperty("gid").GetInt32()));
        }

        ids.Should().Equal(Enumerable.Range(1, 40));
    }
}
