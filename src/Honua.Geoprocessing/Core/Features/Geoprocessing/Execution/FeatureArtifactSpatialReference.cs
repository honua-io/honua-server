// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Geoprocessing.Execution;

internal sealed record FeatureArtifactSpatialReference(string State, int? Srid)
{
    internal const string MemberName = "honua:spatialReference";
    internal const string SchemaVersion = "honua.feature-crs/v1";

    internal bool IsValid => State == "known" && Srid is > 0 || State is "unknown" or "mixed" && Srid is null;

    internal void Write(Utf8JsonWriter writer)
    {
        if (!IsValid)
        {
            throw new InvalidDataException("The output coordinate frame is invalid.");
        }

        writer.WritePropertyName(MemberName);
        writer.WriteStartObject();
        writer.WriteString("schemaVersion", SchemaVersion);
        writer.WriteString("state", State);
        if (Srid is { } srid)
        {
            writer.WriteNumber("srid", srid);
        }

        writer.WriteEndObject();
    }

    // For consumers that must not fail on a damaged frame: an unreadable frame is treated as unverified.
    internal static FeatureArtifactSpatialReference? ReadOrUnknown(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return Read(root);
        }
        catch (InvalidDataException)
        {
            return new FeatureArtifactSpatialReference("unknown", null);
        }
    }

    internal static FeatureArtifactSpatialReference? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("A feature artifact object is required.");
        }

        var members = root.EnumerateObject().Where(property => property.NameEquals(MemberName)).ToArray();
        if (members.Length == 0)
        {
            return null;
        }

        if (members.Length != 1 || members[0].Value.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The output coordinate frame is ambiguous.");
        }

        var value = members[0].Value;
        var properties = value.EnumerateObject().ToArray();
        if (properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length
            || properties.Any(property => property.Name is not ("schemaVersion" or "state" or "srid"))
            || !value.TryGetProperty("schemaVersion", out var schema)
            || schema.ValueKind != JsonValueKind.String
            || schema.GetString() != SchemaVersion
            || !value.TryGetProperty("state", out var state)
            || state.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("The output coordinate frame contract is unsupported.");
        }

        int? srid = null;
        if (value.TryGetProperty("srid", out var number))
        {
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var parsed))
            {
                throw new InvalidDataException("The output coordinate frame is invalid.");
            }

            srid = parsed;
        }

        var result = new FeatureArtifactSpatialReference(state.GetString()!, srid);
        return result.IsValid ? result : throw new InvalidDataException("The output coordinate frame is invalid.");
    }
}

// A mixed inline artifact keeps each feature's own SRID, in feature order, the way spilled stream rows do,
// so a consumer reads the same per-feature frames whether the artifact stayed inline or spilled.
internal static class FeatureArtifactFeatureSrids
{
    internal const string MemberName = "honua:featureSrids";

    internal static void Write(Utf8JsonWriter writer, IEnumerable<IFeature> features)
    {
        writer.WriteStartArray(MemberName);
        foreach (var feature in features)
        {
            writer.WriteNumberValue(Math.Max(feature.Geometry?.SRID ?? 0, 0));
        }

        writer.WriteEndArray();
    }

    internal static int[]? Read(JsonElement root)
    {
        if (!root.TryGetProperty(MemberName, out var member) || member.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var srids = new int[member.GetArrayLength()];
        var index = 0;
        foreach (var item in member.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var srid) || srid < 0)
            {
                throw new InvalidDataException("The per-feature coordinate frames are invalid.");
            }

            srids[index++] = srid;
        }

        return srids;
    }

    internal static void Apply(FeatureCollection features, int[] featureSrids)
    {
        if (featureSrids.Length != features.Count)
        {
            throw new InvalidDataException("The per-feature coordinate frames do not match the feature count.");
        }

        for (var index = 0; index < featureSrids.Length; index++)
        {
            if (features[index].Geometry is { } geometry)
            {
                geometry.SRID = featureSrids[index];
            }
        }
    }
}

internal sealed class FeatureArtifactSpatialReferenceAccumulator
{
    private int? _srid;
    private bool _unknown;
    private bool _mixed;

    internal void Add(Geometry? geometry, bool hasProducerSpatialReference = true)
    {
        if (geometry is null || geometry.IsEmpty)
        {
            return;
        }

        var verified = hasProducerSpatialReference && geometry.SRID > 0;
        if (!verified)
        {
            // A verified frame plus an untagged frame is mixed, in either order.
            if (_srid is not null)
            {
                _mixed = true;
            }

            _unknown = true;
            return;
        }

        if (_unknown || (_srid is { } original && original != geometry.SRID))
        {
            _mixed = true;
        }

        _srid ??= geometry.SRID;
    }

    internal FeatureArtifactSpatialReference Value => _mixed
        ? new("mixed", null)
        : _unknown || _srid is null ? new("unknown", null) : new("known", _srid);
}
