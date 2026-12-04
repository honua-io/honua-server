// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [InlineData("MULTIPOLYGON(((-180 -90,180 -90,180 90,-180 90,-180 -90)))")]
    [InlineData("MULTIPOLYGON(((-180 -90,0 -90,0 90,-180 90,-180 -90)))")]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    public async Task PublishPolygonWithAPoleToPoleEdge_GeographicService_RefusesWithTheReason(string polygon)
    {
        var table = $"world_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (
                    id integer PRIMARY KEY,
                    name text NOT NULL,
                    geom geometry(MultiPolygon, 4326) NOT NULL);
                INSERT INTO public.{table} VALUES (1, 'world', ST_GeomFromText('{polygon}', 4326));
                """);

            var refused = await PostPublishLayerAsync(SquareLayerRequest(table, 4326));

            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Payload);
            refused.Payload.Should().Contain("180 degrees apart");
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }
}
