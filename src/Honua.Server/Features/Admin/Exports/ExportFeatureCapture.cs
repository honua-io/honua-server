// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;

namespace Honua.Server.Features.Admin.Exports;

internal sealed record ExportCaptureSource
{
    public required IFeatureReader Reader { get; init; }
    public required int StorageLayerId { get; init; }
    public required MetadataV2Object Resource { get; init; }
    public required ExportFields Fields { get; init; }
    public required LimitsOptions Limits { get; init; }
    public required IReadOnlyDictionary<string, string> FileMetadata { get; init; }
    public bool IsPartOfLayer { get; init; }
}

// One read of the source layer in WGS 84, written straight to a scratch GeoParquet file. The layer is counted
// before any row is read, so an oversize layer is refused up front; only the identity values and a thumbnail
// sample stay in memory while the rows stream through.
internal sealed class ExportFeatureCapture : IAsyncDisposable
{
    internal const string CaptureIdMetadataKey = "honua:captureId";
    internal const string PublicationIdMetadataKey = "honua:exportId";
    internal const string VersionMetadataKey = "honua:publicationVersion";
    internal const int MaxFeatures = 500_000;
    private const int PageSize = 5000;

    // The tile job runs under the default job timeout, so its single streaming read gets the same budget.
    internal static readonly TimeSpan ReadBudget = JobTimeoutPolicy.Default.MaxDuration;

    private ExportFeatureCapture(Stream geoParquet, string geoParquetSha256, ExportCaptureTally tally)
    {
        GeoParquet = geoParquet;
        GeoParquetSha256 = geoParquetSha256;
        FeatureCount = tally.FeatureCount;
        (Bounds, GeometryTypes) = tally.Extent();
        UndeclaredAttributes = tally.UndeclaredAttributes();
        ThumbnailFeatures = tally.ThumbnailFeatures;
    }

    public Stream GeoParquet { get; }

    public string GeoParquetSha256 { get; }

    public int FeatureCount { get; }

    public double[] Bounds { get; }

    public IReadOnlyList<string> GeometryTypes { get; }

    // Stored attribute keys with no public field; tiles must withhold them as GeoParquet does.
    public ImmutableArray<string> UndeclaredAttributes { get; }

    public IReadOnlyList<Feature> ThumbnailFeatures { get; }

    [RequiresPublishedLayerScope]
    public static async Task<ExportFeatureCapture> ReadAsync(ExportCaptureSource source, CancellationToken cancellationToken)
    {
        var count = await source.Reader.CountAsync(
            source.StorageLayerId, new FeatureQuery { EnforcedMaskedFields = source.Fields.Hidden }, cancellationToken).ConfigureAwait(false);
        if (count > MaxFeatures)
        {
            throw new ExportException($"Export supports at most {MaxFeatures} features per layer; this layer has {count}.");
        }

        var tally = new ExportCaptureTally(source.Fields, count) { IsPartOfLayer = source.IsPartOfLayer };
        var (geoParquet, _) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(
            tally.ObserveAsync(ReadFeaturesAsync(source, cancellationToken), cancellationToken),
            source.Resource,
            BuildEncodingOptions(source),
            cancellationToken).ConfigureAwait(false);
        try
        {
            await AppendIdentityBloomFiltersAsync(geoParquet, source, cancellationToken).ConfigureAwait(false);
            var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(geoParquet, cancellationToken).ConfigureAwait(false));
            geoParquet.Position = 0;
            return new ExportFeatureCapture(geoParquet, sha256, tally);
        }
        catch
        {
            await geoParquet.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static GeoParquetStreamEncodingOptions BuildEncodingOptions(ExportCaptureSource source) => new()
    {
        ObjectIdFieldName = source.Fields.ObjectIdField,
        ReturnGeometry = true,
        OutputSrid = SpatialReference.WGS84.Wkid,
        ReturnZ = true,
        ReturnM = false,
        GeometryLimits = source.Limits.Geometry,
        OutFields = [.. source.Fields.ParquetFields],
        EncodingLimits = GeoParquetLimits.ForArtifact(source.Limits.GeoParquet),
        FileMetadata = source.FileMetadata,
        ObjectIdAsText = source.Fields.IdentityIsObjectId,
        Version = GeoParquetOutputVersion.V2_0
    };

    public ValueTask DisposeAsync() => GeoParquet.DisposeAsync();

    private static async Task AppendIdentityBloomFiltersAsync(
        Stream geoParquet,
        ExportCaptureSource source,
        CancellationToken cancellationToken)
    {
        var fields = source.Fields;
        var identityColumn = fields.IdentityIsObjectId ? fields.ObjectIdField : fields.IdentityField;
        var maxBytes = GeoParquetLimits.ForArtifact(source.Limits.GeoParquet).MaxArtifactBytes;
        try
        {
            await ParquetBloomFilter.AddToTextColumnAsync(geoParquet, identityColumn, cancellationToken).ConfigureAwait(false);
        }
        catch (GeoParquetLimitExceededException) when (maxBytes is { } cap)
        {
            throw new ExportException(
                $"The GeoParquet file with its identity Bloom filters exceeded the {cap}-byte artifact limit (Limits:GeoParquet:MaxArtifactBytes).");
        }

        if (maxBytes is { } artifactCap && geoParquet.Length > artifactCap)
        {
            throw new ExportException(
                $"The GeoParquet file with its identity Bloom filters is {geoParquet.Length} bytes, over the {artifactCap}-byte artifact limit (Limits:GeoParquet:MaxArtifactBytes).");
        }
    }

    [RequiresPublishedLayerScope]
    private static async IAsyncEnumerable<Feature> ReadFeaturesAsync(
        ExportCaptureSource source, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = source.Fields.Hidden,
            OutputSrid = SpatialReference.WGS84.Wkid,
            OrderBy = [new OrderByClause { Field = source.Fields.ObjectIdField }]
        };
        // The rows are pulled while the caller holds the layer scope; an iterator sees its caller's scope on each step.
        if (source.Reader is IStreamingFeatureStore streaming)
        {
            await foreach (var feature in streaming.StreamFeaturesAsync(
                               source.StorageLayerId, query with { StatementBudget = ReadBudget }, cancellationToken)
                               .ConfigureAwait(false))
            {
                yield return feature;
            }

            yield break;
        }

        for (var offset = 0; ; offset += PageSize)
        {
            var page = await source.Reader.QueryAsync(
                source.StorageLayerId, query with { Offset = offset, Limit = PageSize }, cancellationToken).ConfigureAwait(false);
            foreach (var feature in page.Items)
            {
                yield return feature;
            }

            if (page.Items.Length < PageSize)
            {
                yield break;
            }
        }
    }
}
