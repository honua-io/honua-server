// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData(26904)]
    [InlineData(3857)]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task QueryOutSrWithRowsOutsideTheGeographicRange_ServesThoseRowsWithoutGeometry(int outSr)
    {
        var table = $"out_of_range_{Guid.NewGuid():N}";
        try
        {
            await CreateSquareTableAsync(table, 4326);
            TrackPublishedLayer(await PublishLayerAsync(SquareLayerRequest(table, 4326)));
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                INSERT INTO public.{table} VALUES
                    (2, 'beyond the pole', ST_GeomFromText('MULTIPOLYGON(((-157.8 89.5,-157.7 89.5,-157.7 91,-157.8 89.5)))', 4326)),
                    (3, 'projected feet', ST_GeomFromText('MULTIPOLYGON(((1690000 50000,1690100 50000,1690100 50100,1690000 50000)))', 4326));
                """);

            using var query = await GetJsonAsync(FeatureServerQuery(_layerIndex!.Value, $"where=1%3D1&outFields=id&orderByFields=id&outSR={outSr}"));
            var features = query.RootElement.GetProperty("features");
            features.GetArrayLength().Should().Be(3);
            features[0].GetProperty("geometry").GetProperty("rings").GetArrayLength().Should().Be(1);
            foreach (var unprojectable in new[] { features[1], features[2] })
            {
                unprojectable.TryGetProperty("geometry", out var geometry);
                geometry.ValueKind.Should().BeOneOf([JsonValueKind.Null, JsonValueKind.Undefined], "the row cannot be projected");
            }
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }
}
