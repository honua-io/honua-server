// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

[Flags]
internal enum FeatureStreamOrdinates
{
    None = 0,
    Z = 1,
    M = 2,
    Zm = Z | M,
}

internal sealed record FeatureStreamMetadataSummary
{
    public required string CrsState { get; init; }
    public int? Srid { get; init; }
    public FeatureStreamOrdinates Ordinates { get; init; }
    public required string SchemaDigest { get; init; }
}

internal sealed class FeatureStreamMetadataAccumulator
{
    private readonly FeatureArtifactSpatialReferenceAccumulator _crs = new();
    private readonly SortedDictionary<string, string> _schema = new(StringComparer.Ordinal);
    private bool _hasZ;
    private bool _hasM;

    public void Observe(IFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        _crs.Add(feature.Geometry);

        if (feature.Geometry is { IsEmpty: false } geometry)
        {
            var probe = FeatureStreamEwkbCodec.ProbeOrdinates(geometry);
            _hasZ |= probe.HasZ;
            _hasM |= probe.HasM;
        }

        if (feature.Attributes is not { } attributes)
        {
            return;
        }

        foreach (var name in attributes.GetNames())
        {
            var typeTag = FeatureStreamFidelityCodec.CanonicalSchemaType(attributes.GetOptionalValue(name));
            if (!_schema.TryGetValue(name, out var existing) || existing == "null")
            {
                _schema[name] = typeTag;
            }
            else if (typeTag != "null" && existing != typeTag)
            {
                _schema[name] = "mixed";
            }
        }
    }

    public FeatureStreamMetadataSummary BuildSummary()
    {
        var crs = _crs.Value;
        var builder = new StringBuilder();
        foreach (var (name, typeTag) in _schema)
        {
            builder.Append(name).Append('\0').Append(typeTag).Append('\n');
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        var ordinates = FeatureStreamOrdinates.None
            | (_hasZ ? FeatureStreamOrdinates.Z : FeatureStreamOrdinates.None)
            | (_hasM ? FeatureStreamOrdinates.M : FeatureStreamOrdinates.None);
        return new FeatureStreamMetadataSummary
        {
            CrsState = crs.State,
            Srid = crs.Srid,
            Ordinates = ordinates,
            SchemaDigest = digest,
        };
    }
}
