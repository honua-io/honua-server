// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTheory]
    [InlineData("auto", 0, 2)]
    [InlineData("force_custom_plan", 2, 0)]
    public async Task RasterPoints_TinyMaps_ReusePlanOnlyInAutoModeAndRebindBounds(
        string mode, int custom, int generic)
    {
        if (mode != "auto")
        {
            await using var setup = await _source.OpenConnectionAsync();
            await using var force = new NpgsqlCommand("SET plan_cache_mode = force_custom_plan", setup);
            await force.ExecuteNonQueryAsync();
        }

        _publishedExtent = new MetadataV2Bbox { West = -180, East = 180, South = -90, North = 90 };
        var reader = CreateReader("points", Reads.OnePass);
        var query = TinyViewport() with { Limit = null, ExcludeAttributes = true, OutputSrid = 4326 };
        var shifted = query with
        {
            SpatialFilter = query.SpatialFilter!.Value with { EnvelopeMinX = 0.95, EnvelopeMaxX = 1.05 }
        };
        var points = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(8, _ => throw new InvalidOperationException(), (x, y) => points.Add((x, y)))
        {
            Margin = new RasterPointMargin(0.002, 0.002, (_, _) => throw new InvalidOperationException())
        };

        (await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync()).Should().Equal(1);
        (await reader.StreamRasterPointBatchesAsync(shifted, batch).ToArrayAsync()).Should().Equal(1);
        points.Should().Equal((0d, 0d), (1d, 0d));
        await AssertPointMapPlansAsync("tiny-point-map", (mode, custom, generic));
    }

    [IntegrationTest]
    public async Task RasterPoints_TinyMaps_ExcludeWideMarginsWrappedBoundsAndRowPolicies()
    {
        _publishedExtent = new MetadataV2Bbox { West = -180, East = 180, South = -90, North = 90 };
        var reader = CreateReader("points", Reads.OnePass);
        var query = TinyViewport() with { Limit = null, ExcludeAttributes = true, OutputSrid = 4326 };
        var points = new List<(double X, double Y)>();
        var exterior = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(8, _ => throw new InvalidOperationException(), (x, y) => points.Add((x, y)))
        {
            Margin = new RasterPointMargin(0.98, 0.002, (x, y) => exterior.Add((x, y)))
        };
        (await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync()).Should().Equal(1);
        exterior.Should().Equal((1d, 0d));

        var small = batch with { Margin = new RasterPointMargin(0.002, 0.002, (x, y) => exterior.Add((x, y))) };
        var wrapped = query with
        {
            SpatialFilter = query.SpatialFilter!.Value with { EnvelopeMinX = 179.90, EnvelopeMaxX = 179.999 }
        };
        var secured = query with { EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [1L]) };
        (await reader.StreamRasterPointBatchesAsync(wrapped, small).ToArrayAsync()).Should().BeEmpty();
        (await reader.StreamRasterPointBatchesAsync(secured, small).ToArrayAsync()).Should().BeEmpty();
        points.Should().Equal((0d, 0d));
        exterior.Should().Equal((1d, 0d));
        await AssertPointMapPlansAsync("tiny-point-map", ("auto", 0, 0));
    }
}
