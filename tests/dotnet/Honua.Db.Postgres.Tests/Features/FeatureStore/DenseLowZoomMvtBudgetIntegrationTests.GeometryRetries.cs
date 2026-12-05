// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class DenseLowZoomMvtBudgetIntegrationTests
{
    [IntegrationTest]
    public async Task GetMvtTile_SerratedLines_GroupedRetriesMatchSerialFirstFitAndRefusal()
    {
        // Heap insertion order matches primary-key order for the uncapped serial reference.
        await _fixture.ExecuteAsync($"""
            TRUNCATE {_schema}.dense_features;
            INSERT INTO {_schema}.dense_features (objectid, geom, name, payload)
            SELECT i, ST_Transform(ST_Translate(line, 0, -40 - i * 2), 4326), i::text, repeat('x', 128)
            FROM generate_series(1, 64) AS rows(i)
            CROSS JOIN (
                SELECT ST_MakeLine(ST_SetSRID(ST_Point(80 + n * 5, CASE WHEN n % 2 = 0 THEN 1.85 ELSE -1.85 END), 3857)
                                   ORDER BY n) AS line FROM generate_series(0, 319) AS vertices(n)
            ) AS template;
            """);
        var provider = new FixtureConnectionProvider(_fixture.ConnectionString);
        var reader = CreateReader(provider, MetadataV2GeometryType.LineString);
        var options = new TileOptions { TileBuffer = 256, TileExtent = 4096, SimplifyZoom = 0 };
        Task<byte[]?> Read(int cap, int budget) => reader.GetMvtTileAsync(1, 8192, 8192, 14, new FeatureQuery(),
            options, new TileLimits { MaxFeaturesPerTile = cap, MaxTileSize = budget });

        var reference = await Read(0, 6000);
        var serialReads = provider.Opens;
        var grouped = await Read(100, 6000);
        (provider.Opens - serialReads).Should().Be(3);
        serialReads.Should().BeGreaterThan(3, "the serrated fixture needs multiple geometry tolerances");
        grouped.Should().Equal(reference!);
        MvtTileDecoder.Decode(grouped!).FeatureCount.Should().Be(64);
        var expected = await Assert.ThrowsAsync<TileSizeLimitExceededException>(() => Read(0, 1));
        var actual = await Assert.ThrowsAsync<TileSizeLimitExceededException>(() => Read(100, 1));
        actual.EncodedBytes.Should().Be(expected.EncodedBytes);
    }
}
