// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const int StationCount = 300;

    private async Task<PublishedLayerSummary> PublishStationsAsync()
    {
        var table = $"stations_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (
                gid integer PRIMARY KEY, id text, kind text, active boolean, opened timestamptz,
                sales double precision, households integer, geom geometry(Point,4326));
            INSERT INTO public.{table}
            SELECT row, 'S-' || row, CASE row % 2 WHEN 0 THEN 'pump' ELSE 'valve' END, row % 3 = 0,
                now() - (row + 0.5) * interval '1 hour', row, CASE WHEN row <= 150 THEN 1 ELSE 100 END,
                ST_SetSRID(ST_MakePoint(-150 + row, (row % 17) * 9 - 79), 4326)
            FROM generate_series(1, {StationCount}) AS row;
            """);
        return await PublishTableAsync(table, "gid");
    }
}
