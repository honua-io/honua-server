// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Infrastructure.Progress;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ExportEndpointTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/exports")]
    public async Task Export_DensePointTileAtDeepestZoom_KeepsEveryPointAndAttribute()
    {
        const int pointCount = 17_000;
        const int layerIndex = 78;
        var table = $"export_dense_{Guid.NewGuid():N}";
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
                CREATE TABLE public.{table} (id integer PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326) NOT NULL);
                INSERT INTO public.{table} (id, name, geom)
                SELECT n, 'point-' || n, ST_SetSRID(ST_MakePoint(-120 + (n % 130) * 0.5, 10 + (n / 130) * 0.25), 4326)
                FROM generate_series(1, {pointCount}) AS n;
                """);
            RegisterSourceBackedLayer(table, layerIndex, MetadataV2GeometryType.Point);

            var (status, json) = await RunAsync(new
            {
                source = new { kind = "layer", serviceId = WebAppFixture.TestServiceId, layerId = layerIndex },
                exportId = _exportId,
                minZoom = 0,
                maxZoom = 0
            });
            using var completed = json!;
            status.Should().Be(OperationStatus.Completed, Property(completed.RootElement, "errorMessage").ToString());
            var published = Property(completed.RootElement, "publishedExportVersion").Deserialize<PublishedExportVersion>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            var descriptor = await ReadCollectionAsync(published.CollectionKey);
            var features = OnlyTile(await ReadBytesAsync(ArtifactKey(published, descriptor.Artifacts.Pmtiles.Href)))
                .Layers.Should().ContainSingle().Which.Features;

            features.Should().HaveCount(pointCount);
            features.Select(feature => feature.Attributes.GetValueOrDefault("name") as string).Order(StringComparer.Ordinal)
                .Should().Equal(Enumerable.Range(1, pointCount).Select(n => $"point-{n}").Order(StringComparer.Ordinal));
        }
        finally
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{table};");
        }
    }

    private static MvtTile OnlyTile(byte[] archive)
    {
        var header = PMTilesHeader.ReadFrom(archive);
        header.TileEntriesCount.Should().Be(1);
        var tile = archive.AsSpan(checked((int)header.TileDataOffset), checked((int)header.TileDataLength)).ToArray();
        if (header.TileCompression != PMTilesCompression.Gzip)
        {
            return MvtTileDecoder.Decode(tile);
        }

        using var gzip = new GZipStream(new MemoryStream(tile), CompressionMode.Decompress);
        using var inflated = new MemoryStream();
        gzip.CopyTo(inflated);
        return MvtTileDecoder.Decode(inflated.ToArray());
    }
}
