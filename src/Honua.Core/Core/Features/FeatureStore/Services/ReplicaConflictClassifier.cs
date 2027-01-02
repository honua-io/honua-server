// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Services;

public static class ReplicaConflictClassifier
{
    private const string AttributesProperty = "attributes";
    private const string GeometryProperty = "geometry";

    // To a replica, a row that does not read back through its layer is a server delete, even when the row
    // still exists and only the layer filter excludes it.
    public static ReplicaConflictType ForMissingServerRow(FeatureEditOperationKind clientEdit)
        => clientEdit == FeatureEditOperationKind.Delete
            ? ReplicaConflictType.DeleteDelete
            : ReplicaConflictType.UpdateDelete;

    public static ReplicaConflictType Refine(
        ReplicaConflictType current,
        string? clientStateJson,
        string? serverStateJson)
    {
        // Only the generic attribute bucket is a refinement candidate; delete/update and the structural
        // types are already specific. Both sides must be present to compare.
        if (current != ReplicaConflictType.Attribute ||
            string.IsNullOrWhiteSpace(clientStateJson) ||
            string.IsNullOrWhiteSpace(serverStateJson))
        {
            return current;
        }

        try
        {
            using var clientDoc = JsonDocument.Parse(clientStateJson);
            using var serverDoc = JsonDocument.Parse(serverStateJson);
            var client = clientDoc.RootElement;
            var server = serverDoc.RootElement;

            // Geometry-only divergence: the client changed no attribute but the geometry differs.
            return !ClientChangedAttributes(client, server) && GeometryDiffers(client, server)
                ? ReplicaConflictType.Geometry
                : current;
        }
        catch (JsonException)
        {
            // Malformed envelopes are never reclassified; the coarse type stands.
            return current;
        }
    }

    private static bool ClientChangedAttributes(JsonElement client, JsonElement server)
    {
        var clientAttributes = TryGetObject(client, AttributesProperty);
        var serverAttributes = TryGetObject(server, AttributesProperty);

        // If either attribute set is absent we cannot prove the client made no attribute change.
        if (clientAttributes is null || serverAttributes is null)
        {
            return true;
        }

        // Compare only the fields the client supplied; server-only fields the client did not touch are
        // not a client-side change. A client field missing on the server (or with a different value) is.
        foreach (var clientField in clientAttributes.Value.EnumerateObject())
        {
            var serverValue = FindProperty(serverAttributes.Value, clientField.Name);
            if (serverValue is null || !ValuesEqual(clientField.Value, serverValue.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool GeometryDiffers(JsonElement client, JsonElement server)
    {
        var clientGeometry = TryGetGeometry(client);
        var serverGeometry = TryGetGeometry(server);

        // Unknown on either side → not classifiable as a geometry conflict.
        if (clientGeometry is null || serverGeometry is null)
        {
            return false;
        }

        return !GeometriesEqual(clientGeometry.Value, serverGeometry.Value);
    }

    // Structural comparison that ignores property order, whitespace, and a spatialReference
    // present on only one side (server snapshots omit spatialReference when SRID is unknown).
    // Two non-null spatialReference objects are still compared so differing SRIDs stay distinct.
    public static bool GeometriesEqual(JsonElement left, JsonElement right)
        => JsonElementsEqual(left, right, ignoreOneSidedSpatialReference: true);

    private static bool JsonElementsEqual(JsonElement left, JsonElement right, bool ignoreOneSidedSpatialReference)
    {
        if (left.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number)
        {
            return left.TryGetDecimal(out var leftDec) && right.TryGetDecimal(out var rightDec)
                ? leftDec == rightDec
                : left.GetDouble().Equals(right.GetDouble());
        }

        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        return left.ValueKind switch
        {
            JsonValueKind.Object => ObjectsEqual(left, right, ignoreOneSidedSpatialReference),
            JsonValueKind.Array => ArraysEqual(left, right),
            JsonValueKind.String => string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal),
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => true,
            _ => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal),
        };
    }

    private static bool ObjectsEqual(JsonElement left, JsonElement right, bool ignoreOneSidedSpatialReference)
    {
        var leftCount = 0;
        foreach (var prop in left.EnumerateObject())
        {
            var isSpatialRef = ignoreOneSidedSpatialReference
                && string.Equals(prop.Name, "spatialReference", StringComparison.Ordinal);
            if (!right.TryGetProperty(prop.Name, out var rightValue))
            {
                if (isSpatialRef)
                {
                    continue;
                }

                return false;
            }

            if (isSpatialRef && (prop.Value.ValueKind == JsonValueKind.Null || rightValue.ValueKind == JsonValueKind.Null))
            {
                leftCount++;
                continue;
            }

            if (!JsonElementsEqual(prop.Value, rightValue, ignoreOneSidedSpatialReference: false))
            {
                return false;
            }

            leftCount++;
        }

        var rightCount = 0;
        foreach (var prop in right.EnumerateObject())
        {
            var isSpatialRef = ignoreOneSidedSpatialReference
                && string.Equals(prop.Name, "spatialReference", StringComparison.Ordinal);
            if (!left.TryGetProperty(prop.Name, out _))
            {
                if (isSpatialRef)
                {
                    continue;
                }

                return false;
            }

            rightCount++;
        }

        return leftCount == rightCount;
    }

    private static bool ArraysEqual(JsonElement left, JsonElement right)
    {
        if (left.GetArrayLength() != right.GetArrayLength())
        {
            return false;
        }

        using var leftEnum = left.EnumerateArray();
        using var rightEnum = right.EnumerateArray();
        while (leftEnum.MoveNext() && rightEnum.MoveNext())
        {
            if (!JsonElementsEqual(leftEnum.Current, rightEnum.Current, ignoreOneSidedSpatialReference: false))
            {
                return false;
            }
        }

        return true;
    }

    private static JsonElement? TryGetGeometry(JsonElement state)
    {
        if (state.ValueKind == JsonValueKind.Object &&
            state.TryGetProperty(GeometryProperty, out var geometry) &&
            geometry.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            return geometry;
        }

        return null;
    }

    private static JsonElement? TryGetObject(JsonElement state, string property)
    {
        if (state.ValueKind == JsonValueKind.Object &&
            state.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return value;
        }

        return null;
    }

    private static JsonElement? FindProperty(JsonElement container, string name)
    {
        if (container.TryGetProperty(name, out var exact))
        {
            return exact;
        }

        // GSR attribute names are conventionally case-insensitive; fall back to a case-insensitive scan.
        foreach (var property in container.EnumerateObject().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return property.Value;
        }

        return null;
    }

    private static bool ValuesEqual(JsonElement left, JsonElement right)
        // Raw-text comparison is sufficient for the scalar/array/object attribute values stored in the
        // state envelope.
        => string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
}
