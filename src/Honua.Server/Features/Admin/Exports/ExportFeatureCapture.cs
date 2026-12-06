// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Features.Admin.Exports;

// One read of the source layer in WGS 84, shared by the GeoParquet artifact and the descriptor.
internal sealed class ExportFeatureCapture
{
    internal const string CaptureIdMetadataKey = "honua:captureId";
    internal const string PublicationIdMetadataKey = "honua:exportId";
    internal const string VersionMetadataKey = "honua:publicationVersion";
    private const int PageSize = 5000;
    private const int MaxFeatures = 500_000;

    private ExportFeatureCapture(
        QueryResult<Feature> features,
        (double[] Bounds, IReadOnlyList<string> GeometryTypes) extent,
        ImmutableArray<string> undeclaredAttributes)
    {
        Features = features;
        Bounds = extent.Bounds;
        GeometryTypes = extent.GeometryTypes;
        UndeclaredAttributes = undeclaredAttributes;
    }

    public QueryResult<Feature> Features { get; }

    public double[] Bounds { get; }

    public IReadOnlyList<string> GeometryTypes { get; }

    // Stored attribute keys with no public field; tiles must withhold them as GeoParquet does.
    public ImmutableArray<string> UndeclaredAttributes { get; }

    public static async Task<ExportFeatureCapture> ReadAsync(
        IFeatureReader reader,
        int storageLayerId,
        ExportFields fields,
        CancellationToken cancellationToken)
    {
        var features = ImmutableArray.CreateBuilder<Feature>();
        for (var offset = 0; ; offset += PageSize)
        {
            var page = await reader.QueryAsync(storageLayerId, PageQuery(fields, offset), cancellationToken).ConfigureAwait(false);
            features.AddRange(page.Items);
            if (features.Count > MaxFeatures)
            {
                throw new ExportException($"Export supports at most {MaxFeatures} features per layer.");
            }

            if (page.Items.Length < PageSize)
            {
                break;
            }
        }

        RequireUniqueIdentity(features, fields);
        var undeclared = features
            .SelectMany(feature => feature.Attributes.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(key => !fields.IsPublic(key))
            .ToImmutableArray();
        return new ExportFeatureCapture(
            QueryResult<Feature>.Create(features.Count, features.ToImmutable()), Measure(features), undeclared);
    }

    // A rendered feature resolves to exactly one GeoParquet row through this value.
    private static void RequireUniqueIdentity(IEnumerable<Feature> features, ExportFields fields)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var isObjectId = fields.IdentityIsObjectId;
        foreach (var feature in features)
        {
            var value = feature.Attributes.TryGetValue(fields.IdentityField, out var raw)
                ? Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture)
                : isObjectId && feature.Id > 0
                    ? feature.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null;
            if (string.IsNullOrEmpty(value) || !seen.Add(value))
            {
                throw new ExportException(
                    $"Identity field '{fields.IdentityField}' must hold a unique, non-empty value for every feature.");
            }
        }
    }

    public async Task<byte[]> EncodeGeoParquetAsync(ExportParquetEncoding encoding, CancellationToken cancellationToken)
    {
        var fields = encoding.Fields;
        var identityIsObjectId = fields.IdentityIsObjectId;
        var parquetLimits = GeoParquetLimits.ForArtifact(encoding.Limits.GeoParquet);
        var (payload, _) = GeoParquetFeatureWriter.FormatAsGeoParquetStream(Features, encoding.Resource, new GeoParquetStreamEncodingOptions
        {
            ObjectIdFieldName = fields.ObjectIdField,
            ReturnGeometry = true,
            OutputSrid = SpatialReference.WGS84.Wkid,
            ReturnZ = true,
            ReturnM = false,
            GeometryLimits = encoding.Limits.Geometry,
            OutFields = [.. fields.ParquetFields],
            EncodingLimits = parquetLimits,
            FileMetadata = encoding.FileMetadata,
            ObjectIdAsText = identityIsObjectId
        });
        byte[] parquet;
        await using (payload.ConfigureAwait(false))
        using (var copy = new MemoryStream())
        {
            await payload.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            parquet = copy.ToArray();
        }

        var identityColumn = identityIsObjectId ? fields.ObjectIdField : fields.IdentityField;
        var filtered = await ParquetBloomFilter.AddToTextColumnAsync(parquet, identityColumn, cancellationToken).ConfigureAwait(false);
        if (parquetLimits.MaxArtifactBytes is { } maxBytes && filtered.LongLength > maxBytes)
        {
            throw new ExportException(
                $"The GeoParquet file with its identity Bloom filters is {filtered.LongLength} bytes, over the {maxBytes}-byte artifact limit (Limits:GeoParquet:MaxArtifactBytes).");
        }

        return filtered;
    }

    private static FeatureQuery PageQuery(ExportFields fields, int offset) => new()
    {
        EnforcedMaskedFields = fields.Hidden,
        OutputSrid = SpatialReference.WGS84.Wkid,
        OrderBy = [new OrderByClause { Field = fields.ObjectIdField }],
        Offset = offset,
        Limit = PageSize
    };

    private static (double[] Bounds, IReadOnlyList<string> GeometryTypes) Measure(IEnumerable<Feature> features)
    {
        var reader = new WKBReader();
        var envelope = new Envelope();
        var types = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var feature in features)
        {
            if (feature.Geometry is not { Length: > 0 } wkb)
            {
                continue;
            }

            var geometry = reader.Read(wkb);
            if (!geometry.IsEmpty)
            {
                envelope.ExpandToInclude(geometry.EnvelopeInternal);
                types.Add(geometry.GeometryType);
            }
        }

        if (envelope.IsNull || envelope.Width <= 0 || envelope.Height <= 0)
        {
            throw new ExportException("Export needs features whose geometries cover an area.");
        }

        return ([envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY], types.ToList());
    }
}

internal sealed record ExportParquetEncoding(
    MetadataV2Object Resource,
    ExportFields Fields,
    LimitsOptions Limits)
{
    public required IReadOnlyDictionary<string, string> FileMetadata { get; init; }
}
