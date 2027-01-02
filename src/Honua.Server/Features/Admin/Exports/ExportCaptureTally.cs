// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Features.Admin.Exports;

// What the descriptor, the tiles and the thumbnail need from a capture, gathered as the rows stream past.
internal sealed class ExportCaptureTally(ExportFields fields, long expectedCount)
{
    private readonly HashSet<string> _identities = new(StringComparer.Ordinal);
    private readonly HashSet<string> _attributeKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedSet<string> _geometryTypes = new(StringComparer.Ordinal);
    private readonly Envelope _envelope = new();
    private readonly WKBReader _wkbReader = new();
    private readonly List<Feature> _thumbnailFeatures = [];
    private readonly long _thumbnailStride = Math.Max(1, (expectedCount + ExportThumbnail.MaxFeatures - 1) / ExportThumbnail.MaxFeatures);
    private readonly bool _identityIsObjectId = fields.IdentityIsObjectId;

    public bool IsPartOfLayer { get; init; }

    public int FeatureCount { get; private set; }

    public IReadOnlyList<Feature> ThumbnailFeatures => _thumbnailFeatures;

    public async IAsyncEnumerable<Feature> ObserveAsync(
        IAsyncEnumerable<Feature> features, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            Observe(feature);
            yield return feature;
        }
    }

    public (double[] Bounds, IReadOnlyList<string> GeometryTypes) Extent()
    {
        if (_envelope.IsNull)
        {
            throw new ExportException(IsPartOfLayer
                ? "The requester of this Export may read no feature of this Layer that has a geometry."
                : "Export needs at least one feature with a non-empty geometry.");
        }

        return ([_envelope.MinX, _envelope.MinY, _envelope.MaxX, _envelope.MaxY], _geometryTypes.ToList());
    }

    public ImmutableArray<string> UndeclaredAttributes()
        => [.. _attributeKeys.Where(key => !fields.IsPublic(key))];

    private void Observe(Feature feature)
    {
        if (FeatureCount == ExportFeatureCapture.MaxFeatures)
        {
            throw new ExportException($"Export supports at most {ExportFeatureCapture.MaxFeatures} features per layer.");
        }

        RequireUniqueIdentity(feature);
        _attributeKeys.UnionWith(feature.Attributes.Keys);
        Measure(feature);
        if (FeatureCount % _thumbnailStride == 0 && _thumbnailFeatures.Count < ExportThumbnail.MaxFeatures)
        {
            _thumbnailFeatures.Add(WithNumericDecimals(feature));
        }

        FeatureCount++;
    }

    private Feature WithNumericDecimals(Feature feature)
    {
        if (fields.ExactDecimals.Length == 0)
        {
            return feature;
        }

        var attributes = feature.Attributes.ToBuilder();
        ExactDecimalAttributes.ReadAsNumbers(fields.ExactDecimals, attributes);
        return feature with { Attributes = attributes.ToImmutable() };
    }

    // A rendered feature resolves to exactly one GeoParquet row through this value.
    private void RequireUniqueIdentity(Feature feature)
    {
        var value = feature.Attributes.TryGetValue(fields.IdentityField, out var raw)
            ? Convert.ToString(raw, CultureInfo.InvariantCulture)
            : _identityIsObjectId && feature.Id > 0
                ? feature.Id.ToString(CultureInfo.InvariantCulture)
                : null;
        if (string.IsNullOrEmpty(value) || !_identities.Add(value))
        {
            throw new ExportException(
                $"Identity field '{fields.IdentityField}' must hold a unique, non-empty value for every feature.");
        }
    }

    private void Measure(Feature feature)
    {
        if (feature.Geometry is not { Length: > 0 } wkb)
        {
            return;
        }

        var geometry = _wkbReader.Read(wkb);
        if (!geometry.IsEmpty)
        {
            _envelope.ExpandToInclude(geometry.EnvelopeInternal);
            _geometryTypes.Add(geometry.GeometryType);
        }
    }
}
