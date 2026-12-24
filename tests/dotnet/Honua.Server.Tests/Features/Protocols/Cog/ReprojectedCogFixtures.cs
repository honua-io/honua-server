// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Server.Tests.Features.Protocols.Cog;

// The EPSG:32633 files and reference values written by scripts/test-data/raster/generate-reprojected-cog-fixtures.py.
internal static class ReprojectedCogFixtures
{
    public const string RgbUint16 = "utm33_rgb_uint16.tif";
    public const string Lines = "utm33_lines_uint8.tif";
    public const string Checkerboard = "utm33_checkerboard_nodata_uint8.tif";
    public const string NoOverviews = "utm33_no_overviews_uint8.tif";
    public const string MaskedSmallOverviewTiles = "utm33_masked_small_overview_tiles_uint16.tif";
    public const string Striped = "utm33_striped_uint8.tif";
    public const string ControlPointsOnly = "utm33_control_points_only_uint8.tif";
    public const double OriginEasting = 500_000.0;
    public const double OriginNorthing = 5_560_480.0;
    public const double PixelSize = 10.0;
    public const int SourceSize = 2048;

    public static readonly MetadataV2LayerType ImageLayerType = Enum.GetValues<MetadataV2LayerType>()
        .Single(static type => ServiceProtocols.IsPreferredPublicationType(ServiceProtocols.ImageServer, type));

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web);

    public static string PathOf(string file) => Path.Join(AppContext.BaseDirectory, "ReprojectedCogFixtures", file);

    public static ReprojectedCogManifest ReadManifest()
        => JsonSerializer.Deserialize<ReprojectedCogManifest>(File.ReadAllText(PathOf("manifest.json")), ManifestOptions)!;

    public static ReferenceSamples ReadReference(ReferenceTile tile)
    {
        using var archive = new GZipStream(File.OpenRead(PathOf(tile.File)), CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        archive.CopyTo(buffer);
        var bytes = buffer.ToArray();
        const int pixels = 256 * 256;
        var samples = new ushort[pixels * 3];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2));
        }

        return new ReferenceSamples(samples, bytes.AsSpan(samples.Length * 2, pixels).ToArray());
    }

    public static async Task<(CogRegistration Registration, CountingRangeReader Reader)> OpenAsync(string file)
    {
        var reader = new CountingRangeReader(await File.ReadAllBytesAsync(PathOf(file)));
        var metadata = await new CogMetadataExtractor().ReadMetadataAsync(reader, "bucket", file);
        reader.Reset();
        return (new CogRegistration
        {
            Id = 1,
            LayerId = 1,
            Name = file,
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            ObjectKey = file,
            ObjectETag = CountingRangeReader.ETag,
            ObjectSizeBytes = reader.Length,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Metadata = metadata,
        }, reader);
    }
}

internal sealed record ReprojectedCogManifest(ReferenceTile[] ReferenceTiles, LinePositions[] LinePositions);

internal sealed record ReferenceTile(string File, string TileMatrixSet, int Level, int Row, int Col, string Resampling);

internal sealed record LinePositions(string TileMatrixSet, int Level, int Row, int Col, LinePoint[] Points);

internal sealed record LinePoint(string Line, double X, double Y);

// Samples are interleaved by pixel, three bands.
internal sealed record ReferenceSamples(ushort[] Samples, byte[] Mask);

internal sealed class CountingRangeReader(byte[] data) : ICloudRangeReader
{
    public const string ETag = "fixture-etag";
    private int _readCount;

    public int ReadCount => Volatile.Read(ref _readCount);

    public long Length => data.Length;

    public CloudStorageProvider Provider => CloudStorageProvider.AwsS3;

    public void Reset() => Volatile.Write(ref _readCount, 0);

    public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _readCount);
        var available = (int)Math.Min(length, data.Length - offset);
        return Task.FromResult(data.AsSpan((int)offset, available).ToArray());
    }

    public Task<byte[]> ReadRangeAsync(string bucket, string key, long offset, int length, string etag, CancellationToken cancellationToken = default)
        => ReadRangeAsync(bucket, key, offset, length, cancellationToken);

    public Task<Stream> ReadRangeStreamAsync(string bucket, string key, long offset, int length, CancellationToken cancellationToken = default)
        => Task.FromResult<Stream>(new MemoryStream(data, (int)offset, length));

    public Task<long> GetObjectSizeAsync(string bucket, string key, CancellationToken cancellationToken = default)
        => Task.FromResult<long>(data.Length);

    public Task<CloudObjectMetadata> GetObjectMetadataAsync(string bucket, string key, CancellationToken cancellationToken = default)
        => Task.FromResult(new CloudObjectMetadata { SizeBytes = data.Length, ETag = ETag });
}
