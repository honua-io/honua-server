// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal sealed record DerivedZarrVersionInput
{
    public required ICloudRangeReader RangeReader { get; init; }
    public required string Bucket { get; init; }
    public required string RootPath { get; init; }
    public required ZarrStoreMetadata Metadata { get; init; }
}

internal static class MultidimDerivedZarrVersioning
{
    private static readonly string[] RootMetadataCandidates = ["zarr.json", ".zmetadata", ".zgroup"];

    public static async Task<string> ComputeFromScannedStoreAsync(
        DerivedZarrVersionInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var normalizedRoot = input.RootPath.Trim().TrimEnd('/');
        var sb = new StringBuilder();
        sb.Append("honua-derived-zarr-v1|format=").Append((int)input.Metadata.ZarrFormat);
        sb.Append("|srid=").Append(input.Metadata.Srid.ToString(CultureInfo.InvariantCulture));
        sb.Append("|yAsc=").Append(input.Metadata.YAxisAscending ? "1" : "0");
        AppendExtent(sb, input.Metadata.Extent);
        AppendTemporal(sb, input.Metadata.Temporal);
        AppendAxes(sb, input.Metadata.Axes);

        var root = new ZarrStoreRoot(input.Bucket, normalizedRoot);
        var rootEtag = await TryReadFirstRootETagAsync(input.RangeReader, root, cancellationToken)
            .ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(rootEtag))
        {
            sb.Append("|rootEtag=").Append(rootEtag);
        }

        await AppendArraysAsync(sb, input, cancellationToken).ConfigureAwait(false);
        return FormatDigest(sb.ToString());
    }

    public static string ComputeDeferredVersion(long zarrStoreId, MultidimensionalCoverageMetadata? sourceMetadata)
    {
        var sb = new StringBuilder();
        sb.Append("honua-derived-zarr-deferred-v1|store=").Append(zarrStoreId.ToString(CultureInfo.InvariantCulture));
        if (sourceMetadata is not null)
        {
            sb.Append("|format=").Append(sourceMetadata.Format);
            sb.Append("|srid=").Append(sourceMetadata.Srid.ToString(CultureInfo.InvariantCulture));
            sb.Append("|yAsc=").Append(sourceMetadata.HasYAxisOrientation ? (sourceMetadata.YAxisAscending ? "1" : "0") : "u");
            if (sourceMetadata.Extent is { } ext)
            {
                AppendExtent(sb, ext);
            }

            AppendTemporal(sb, sourceMetadata.Temporal);
            foreach (var v in sourceMetadata.Variables.OrderBy(static x => x.FullName ?? x.Name, StringComparer.Ordinal))
            {
                sb.Append("|var=").Append(v.FullName ?? v.Name).Append(':').Append(v.DataType);
                sb.Append('[').Append(string.Join(',', v.Dimensions.Select(static d => $"{d.Name}={d.Size}"))).Append(']');
            }
        }

        return FormatDigest(sb.ToString());
    }

    private static async Task AppendArraysAsync(
        StringBuilder sb,
        DerivedZarrVersionInput input,
        CancellationToken cancellationToken)
    {
        var context = new VersionDigestContext(sb, input, input.RootPath.Trim().TrimEnd('/'));
        foreach (var array in input.Metadata.Arrays.OrderBy(static a => a.Name, StringComparer.Ordinal))
        {
            sb.Append("|arr=").Append(array.Name)
                .Append(':').Append(array.RelativePath)
                .Append(':').Append(array.DataType)
                .Append(':').Append(array.Order)
                .Append(':').Append(array.Compressor ?? "none")
                .Append(':').Append(string.Join('x', array.Shape))
                .Append(':').Append(string.Join('x', array.Chunks))
                .Append(':').Append(string.Join(',', array.DimensionNames));

            await AppendArrayObjectETagsAsync(context, array, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AppendArrayObjectETagsAsync(
        VersionDigestContext context,
        ZarrArrayMetadata array,
        CancellationToken cancellationToken)
    {
        var metaSegment = array.ZarrFormat == ZarrFormatVersion.V3 ? "zarr.json" : ".zarray";
        var arrayBase = string.IsNullOrWhiteSpace(array.RelativePath)
            ? context.NormalizedRoot
            : ZarrMetadataExtractor.JoinKey(context.NormalizedRoot, array.RelativePath);
        await AppendObjectETagAsync(context, (arrayBase, metaSegment, "|aEtag="), cancellationToken)
            .ConfigureAwait(false);

        var firstChunk = BuildOriginChunkKey(array);
        await AppendObjectETagAsync(context, (arrayBase, firstChunk, "|c0Etag="), cancellationToken)
            .ConfigureAwait(false);

        var tailChunk = BuildTailChunkKey(array);
        if (!string.Equals(tailChunk, firstChunk, StringComparison.Ordinal))
        {
            await AppendObjectETagAsync(context, (arrayBase, tailChunk, "|cLastEtag="), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task AppendObjectETagAsync(
        VersionDigestContext context,
        (string ArrayBase, string Segment, string Prefix) target,
        CancellationToken cancellationToken)
    {
        var location = new ZarrStoreRoot(context.Input.Bucket, ZarrMetadataExtractor.JoinKey(target.ArrayBase, target.Segment));
        var etag = await TryReadObjectETagAsync(context.Input.RangeReader, location, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(etag))
        {
            context.Builder.Append(target.Prefix).Append(etag);
        }
    }

    private readonly record struct VersionDigestContext(
        StringBuilder Builder,
        DerivedZarrVersionInput Input,
        string NormalizedRoot);

    private static string BuildOriginChunkKey(ZarrArrayMetadata array)
        => FormatChunkKey(array, Enumerable.Repeat("0", array.Shape.Length));

    private static string BuildTailChunkKey(ZarrArrayMetadata array)
    {
        var indices = new string[array.Shape.Length];
        for (var i = 0; i < array.Shape.Length; i++)
        {
            var chunkSize = i < array.Chunks.Length && array.Chunks[i] > 0 ? array.Chunks[i] : 1;
            var lastIndex = array.Shape[i] > 0 ? (array.Shape[i] - 1) / chunkSize : 0;
            indices[i] = lastIndex.ToString(CultureInfo.InvariantCulture);
        }

        return FormatChunkKey(array, indices);
    }

    private static string FormatChunkKey(ZarrArrayMetadata array, IEnumerable<string> indices)
    {
        if (array.Shape.Length == 0)
        {
            return array.ChunkKeyEncoding.RankZeroKey;
        }

        var joined = string.Join(array.ChunkKeyEncoding.Separator, indices);
        return string.IsNullOrEmpty(array.ChunkKeyEncoding.Prefix)
            ? joined
            : array.ChunkKeyEncoding.Prefix + array.ChunkKeyEncoding.Separator + joined;
    }

    private static async Task<string?> TryReadFirstRootETagAsync(
        ICloudRangeReader reader,
        ZarrStoreRoot root,
        CancellationToken cancellationToken)
    {
        foreach (var segment in RootMetadataCandidates)
        {
            var key = ZarrMetadataExtractor.JoinKey(root.RootPath, segment);
            var etag = await TryReadObjectETagAsync(reader, new ZarrStoreRoot(root.Bucket, key), cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(etag))
            {
                return segment + ":" + etag;
            }
        }

        return null;
    }

    private static async Task<string?> TryReadObjectETagAsync(
        ICloudRangeReader reader,
        ZarrStoreRoot objectLocation,
        CancellationToken cancellationToken)
    {
        try
        {
            var meta = await reader.GetObjectMetadataAsync(objectLocation.Bucket, objectLocation.RootPath, cancellationToken)
                .ConfigureAwait(false);
            return meta?.ETag;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void AppendExtent(StringBuilder sb, RasterExtent extent)
    {
        sb.Append("|ext=")
            .Append(extent.XMin.ToString("R", CultureInfo.InvariantCulture)).Append(',')
            .Append(extent.YMin.ToString("R", CultureInfo.InvariantCulture)).Append(',')
            .Append(extent.XMax.ToString("R", CultureInfo.InvariantCulture)).Append(',')
            .Append(extent.YMax.ToString("R", CultureInfo.InvariantCulture));
    }

    private static void AppendTemporal(StringBuilder sb, TemporalExtent? temporal)
    {
        if (temporal is null)
        {
            return;
        }

        sb.Append("|t=")
            .Append(temporal.Start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(temporal.End.ToString("O", CultureInfo.InvariantCulture)).Append(',')
            .Append(temporal.StepCount.ToString(CultureInfo.InvariantCulture));
    }

    private static void AppendAxes(StringBuilder sb, ZarrAxis[] axes)
    {
        foreach (var axis in axes.OrderBy(static a => a.Name, StringComparer.Ordinal))
        {
            sb.Append("|ax=").Append(axis.Name)
                .Append(':').Append(axis.Count.ToString(CultureInfo.InvariantCulture))
                .Append(':').Append(axis.Start.ToString("R", CultureInfo.InvariantCulture))
                .Append(':').Append(axis.End.ToString("R", CultureInfo.InvariantCulture))
                .Append(':').Append(axis.Unit ?? string.Empty);
        }
    }

    private static string FormatDigest(string payload)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return "v1:" + Convert.ToHexStringLower(hash)[..32];
    }
}
