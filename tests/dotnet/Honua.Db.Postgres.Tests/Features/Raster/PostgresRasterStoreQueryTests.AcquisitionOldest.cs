// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterStoreQueryTests
{
    [IntegrationTest]
    public async Task ExportAndIdentifyMosaicAsync_OldestStrategyWithDefaultOrdering_OldestRasterWinsOverlapPixel()
    {
        var (schemaName, ids) = await SeedMosaicStackAsync();
        try
        {
            var store = CreateStore(schemaName);

            var winner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, RasterMosaicOrdering.AcquisitionNewest);

            winner.Should().Be(20);

            var identify = await store.IdentifyMosaicAsync(
                LayerId, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, x: 1.5, y: 1.5, srid: 4326,
                ordering: RasterMosaicOrdering.AcquisitionNewest);

            identify.HasData.Should().BeTrue();
            Convert.ToDouble(identify.BandValues[1], CultureInfo.InvariantCulture).Should().Be(20);
            identify.ContributingRasterIds.Should().Equal([ids.West]);

            var reversedWinner = await ExportAndSampleOverlapPixelAsync(
                store, [ids.West, ids.OverlapNewest, ids.East],
                RasterMergeStrategy.Oldest, RasterMosaicOrdering.AcquisitionOldest);

            reversedWinner.Should().Be(5);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}
