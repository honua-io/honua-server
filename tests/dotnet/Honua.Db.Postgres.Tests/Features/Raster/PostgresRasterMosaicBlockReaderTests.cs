// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using static Honua.Db.Postgres.Tests.Features.Raster.RasterBlockCopies;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[Collection("Database")]
public sealed class PostgresRasterMosaicBlockReaderTests(PostgresFixture fixture)
{
    private static readonly RasterSpec[] MosaicRasters = [FineRaster, WestRaster, EastRaster];

    private static readonly RasterMosaicOrdering[] Orderings =
        [RasterMosaicOrdering.Northwest, RasterMosaicOrdering.AcquisitionNewest];

    private readonly RasterBlockCopies _copies = new(fixture);

    private sealed record MosaicCase(RasterMergeStrategy MergeStrategy, RasterMosaicOrdering Ordering);

    // A ClipExtentFrame covers the clip extent at that output size; without one the export keeps the clipped pixels.
    private sealed record MosaicExportCase(Aoi Aoi, MosaicCase Mosaic, (int Width, int Height)? ClipExtentFrame);

    [IntegrationTest]
    public Task ClippedMosaicExport_MatchesWholeRasters()
        => _copies.WithCopiesAsync(MosaicRasters, async copies =>
        {
            var store = _copies.CreateStore(copies.SchemaName);
            foreach (var exportCase in ExportCases())
            {
                var query = ExportQuery(exportCase);
                var because = $"{exportCase.Aoi.Name} {exportCase.Mosaic} frame={exportCase.ClipExtentFrame}";
                var mosaic = exportCase.Mosaic;

                var whole = await store.ExportMosaicAsync(WholeLayer, copies.Whole, mosaic.MergeStrategy, query, mosaic.Ordering);
                var tiled = await store.ExportMosaicAsync(TiledLayer, copies.Tiled, mosaic.MergeStrategy, query, mosaic.Ordering);

                tiled.Data.Should().NotBeEmpty(because);
                tiled.Data.Should().Equal(whole.Data, because);
            }
        });

    [IntegrationTest]
    public Task ClippedMosaicStatisticsAndBandVectors_MatchWholeRasters()
        => _copies.WithCopiesAsync(MosaicRasters, async copies =>
        {
            var store = _copies.CreateStore(copies.SchemaName);
            foreach (var aoi in Aois().Where(MeetsMosaic))
            {
                var tiledStatistics = await store.GetClippedMosaicStatisticsAsync(
                    TiledLayer, copies.Tiled, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid);
                var wholeStatistics = await store.GetClippedMosaicStatisticsAsync(
                    WholeLayer, copies.Whole, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid);
                tiledStatistics.Should().BeEquivalentTo(wholeStatistics, options => options.WithStrictOrdering(), aoi.Name);

                var tiledVectors = await store.ReadClippedBandVectorsAsync(
                    TiledLayer, copies.Tiled, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid, bands: null, maxPixels: 4_000_000);
                var wholeVectors = await store.ReadClippedBandVectorsAsync(
                    WholeLayer, copies.Whole, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid, bands: null, maxPixels: 4_000_000);
                tiledVectors.Should().BeEquivalentTo(wholeVectors, aoi.Name);
            }
        });

    [IntegrationTest]
    public Task ClippedMosaicReads_ClipMissingEveryRaster_AreEmpty()
        => _copies.WithCopiesAsync(MosaicRasters, async copies =>
        {
            var store = _copies.CreateStore(copies.SchemaName);
            foreach (var aoi in Aois().Where(aoi => !MeetsMosaic(aoi)))
            {
                var export = await store.ExportMosaicAsync(
                    TiledLayer, copies.Tiled, RasterMergeStrategy.Newest,
                    new RasterQuery { OutputFormat = RasterFormat.TIFF, ClipRegion = new RasterClipRegion { Geometry = aoi.Wkb, Srid = aoi.Srid } });
                export.Data.Should().BeEmpty(aoi.Name);

                var statistics = await store.GetClippedMosaicStatisticsAsync(
                    TiledLayer, copies.Tiled, RasterMergeStrategy.Newest, aoi.Wkb, aoi.Srid);
                statistics.Should().BeEmpty(aoi.Name);
            }
        });

    private static bool MeetsMosaic(Aoi aoi) => aoi.Name is "triangle" or "straddle" or "geographic";

    private static IEnumerable<MosaicCase> MosaicCases()
        => Orderings.Select(static ordering => new MosaicCase(RasterMergeStrategy.Newest, ordering))
            .Append(new MosaicCase(RasterMergeStrategy.Oldest, RasterMosaicOrdering.Northwest))
            .Append(new MosaicCase(RasterMergeStrategy.Max, RasterMosaicOrdering.AcquisitionNewest));

    private static IEnumerable<MosaicExportCase> ExportCases()
        => from aoi in Aois().Where(MeetsMosaic)
           from mosaic in MosaicCases()
           from clipExtentFrame in new (int Width, int Height)?[] { null, (96, 80) }
           select new MosaicExportCase(aoi, mosaic, clipExtentFrame);

    private static RasterQuery ExportQuery(MosaicExportCase exportCase)
        => new()
        {
            OutputFormat = RasterFormat.TIFF,
            ClipRegion = new RasterClipRegion { Geometry = exportCase.Aoi.Wkb, Srid = exportCase.Aoi.Srid },
            CoverClipExtent = exportCase.ClipExtentFrame.HasValue,
            OutputWidth = exportCase.ClipExtentFrame?.Width,
            OutputHeight = exportCase.ClipExtentFrame?.Height
        };
}
