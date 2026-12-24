// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.FileStorage;
using Honua.Server.Tests.Features.Protocols.Cog;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit.Abstractions;
using static Honua.Server.Tests.Features.Protocols.Cog.CogObjectStoreEmulator;

namespace Honua.Server.Tests.Scale;

// Run with an EPSG:32633 COG in HONUA_SCALE_COG_PATH; generate-reprojected-cog-fixtures.py --scale writes one.
[Collection("Emulators")]
[Protocol(TestProtocols.ImageServer)]
public sealed class CogReprojectionScaleTests(ITestOutputHelper output)
{
    private const string CogPathEnv = "HONUA_SCALE_COG_PATH";
    private const int TileCount = 500;
    private const int Concurrency = 8;
    private const int Seed = 6910;
    private const double MercatorLimit = 20_037_508.342789244;

    // protects=map clients pan reprojected imagery without waiting; fails_when=p95 reaches 250 ms or a tile needs more
    // than 16 stored tiles; no_claim=object stores outside the host, cold metadata or repeated tiles.
    [ScaleTest(CogPathEnv, BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /rest/services/{id}/ImageServer/tile/{level}/{row}/{col}")]
    public async Task ImageServerTile_RandomReprojectedTiles_StayWithinLatencyAndReadLimits()
    {
        var path = Environment.GetEnvironmentVariable(CogPathEnv)!;
        var metadata = await ReadMetadataAsync(path);
        var recorder = new RecordingRangeReader(new AwsS3RangeReader(CreateClient()));
        await using var host = new AsyncFixture(CreateFixture(recorder));
        await host.Fixture.InitializeAsync();
        await RegisterAsync(host.Fixture.Client, path);
        var tiles = ChooseTiles(metadata.Extent);
        using (var warm = await host.Fixture.Client.GetAsync(Url(CenterTile(metadata.Extent, 14))))
        {
            warm.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var maxSourceTiles = await MeasureSourceTilesAsync(host.Fixture.Client, recorder, (metadata, tiles.Take(100).ToArray()));
        var latencies = await MeasureLatenciesAsync(host.Fixture.Client, tiles.Skip(100).ToArray());

        output.WriteLine($"source {metadata.Width}x{metadata.Height}x{metadata.BandCount} {metadata.PixelType} {metadata.Compression}, processors {Environment.ProcessorCount}");
        output.WriteLine($"tiles timed {latencies.Length}, concurrency {Concurrency}, p50 {Percentile(latencies, 0.50):F1} ms, p95 {Percentile(latencies, 0.95):F1} ms, p99 {Percentile(latencies, 0.99):F1} ms, max {latencies[^1]:F1} ms");
        output.WriteLine($"most stored tiles read for one output tile {maxSourceTiles}");
        latencies.Should().HaveCount(TileCount);
        Percentile(latencies, 0.95).Should().BeLessThan(250);
        maxSourceTiles.Should().BeInRange(1, 16);
    }

    private static async Task<int> MeasureSourceTilesAsync(
        HttpClient client,
        RecordingRangeReader recorder,
        (CogMetadata Metadata, (int Level, int Row, int Col)[] Tiles) sample)
    {
        var stored = sample.Metadata.OverviewLevels.SelectMany(static level => level.TileOffsets).Order().ToArray();
        var most = 0;
        foreach (var tile in sample.Tiles)
        {
            recorder.Reset();
            using var response = await client.GetAsync(Url(tile));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            most = Math.Max(most, recorder.Reads.Sum(read => stored.Count(offset => offset >= read.Offset && offset < read.Offset + read.Length)));
        }

        return most;
    }

    private static async Task<double[]> MeasureLatenciesAsync(HttpClient client, (int Level, int Row, int Col)[] tiles)
    {
        var latencies = new ConcurrentBag<double>();
        await Parallel.ForEachAsync(tiles, new ParallelOptions { MaxDegreeOfParallelism = Concurrency }, async (tile, token) =>
        {
            var started = Stopwatch.GetTimestamp();
            using var response = await client.GetAsync(Url(tile), token);
            await response.Content.ReadAsByteArrayAsync(token);
            latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        });
        return [.. latencies.Order()];
    }

    // The first 100 tiles count reads one at a time and the rest are timed, so no timed tile has a cached grid by design.
    private static (int Level, int Row, int Col)[] ChooseTiles(RasterExtent extent)
    {
        var random = new Random(Seed);
        return Enumerable.Range(0, TileCount + 100).Select(_ =>
        {
            var easting = extent.XMin + (random.NextDouble() * (extent.XMax - extent.XMin));
            var northing = extent.YMin + (random.NextDouble() * (extent.YMax - extent.YMin));
            return TileAt((easting, northing), random.Next(8, 15));
        }).ToArray();
    }

    private static (int Level, int Row, int Col) CenterTile(RasterExtent extent, int level)
        => TileAt(((extent.XMin + extent.XMax) / 2, (extent.YMin + extent.YMax) / 2), level);

    private static (int Level, int Row, int Col) TileAt((double X, double Y) utm, int level)
    {
        var mercator = Utm33TransformService.Transform(utm, (32633, 3857));
        var span = 2 * MercatorLimit / (1 << level);
        return (level, (int)((MercatorLimit - mercator.Y) / span), (int)((mercator.X + MercatorLimit) / span));
    }

    private static string Url((int Level, int Row, int Col) tile)
        => $"/rest/services/1/ImageServer/tile/{tile.Level}/{tile.Row}/{tile.Col}?format=png";

    private static double Percentile(double[] ordered, double share)
        => ordered[(int)Math.Ceiling(share * ordered.Length) - 1];

    private static async Task<CogMetadata> ReadMetadataAsync(string path)
        => await new CogMetadataExtractor().ReadMetadataAsync(new CountingRangeReader(await File.ReadAllBytesAsync(path)), "bucket", "scale.tif");

    private static async Task RegisterAsync(HttpClient client, string path)
    {
        var objectKey = $"scale/{Guid.NewGuid():N}.tif";
        await UploadAsync(objectKey, path);
        using var response = await client.PostAsJsonAsync(
            "/api/v1/admin/cloud-rasters",
            new { layerId = 1, name = "scale", provider = "AwsS3", bucket = Bucket, objectKey });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    private static WebAppFixture CreateFixture(ICloudRangeReader reader)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("scale-resource", "scale-resource", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("scale-binding", "scale-resource", "rasters:1", storageLayerId: 1)
            .AddService("scale-service", "scale-service", protocols: [ServiceProtocols.ImageServer])
            .AddPublication(
                "scale-publication",
                "scale-service",
                "scale-resource",
                layerIndex: 1,
                storageBindingId: "scale-binding",
                publicationType: ReprojectedCogFixtures.ImageLayerType)
            .BuildProvider();
        return new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphProvider>();
            services.RemoveAll<IMetadataV2GraphStore>();
            services.AddSingleton<IMetadataV2GraphProvider>(graph);
            services.AddSingleton<IMetadataV2GraphStore>(graph);
            services.RemoveAll<ICloudRangeReader>();
            services.AddSingleton(reader);
        });
    }

    private sealed class AsyncFixture(WebAppFixture fixture) : IAsyncDisposable
    {
        public WebAppFixture Fixture => fixture;

        public async ValueTask DisposeAsync() => await fixture.DisposeAsync();
    }
}
