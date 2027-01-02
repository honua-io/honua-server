// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static class ReplicaConflictDiff
{
    private const string AttributesProperty = "attributes";
    private const string GeometryProperty = "geometry";

    public static (bool? GeometryChanged, ReplicaConflictFieldChange[] FieldChanges) Compute(
        JsonElement? baseState,
        JsonElement? clientState,
        JsonElement? serverState)
    {
        var fieldChanges = ComputeFieldChanges(baseState, clientState, serverState);
        var geometryChanged = ComputeGeometryChanged(clientState, serverState);
        return (geometryChanged, fieldChanges);
    }

    private static ReplicaConflictFieldChange[] ComputeFieldChanges(
        JsonElement? baseState,
        JsonElement? clientState,
        JsonElement? serverState)
    {
        var baseAttributes = TryGetObject(baseState, AttributesProperty);
        var clientAttributes = TryGetObject(clientState, AttributesProperty);
        var serverAttributes = TryGetObject(serverState, AttributesProperty);

        // A field comparison is only meaningful when at least the two conflicting sides are present.
        if (clientAttributes is null || serverAttributes is null)
        {
            return [];
        }

        var fieldNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (baseAttributes is not null)
        {
            CollectKeys(baseAttributes, fieldNames);
            CollectKeys(clientAttributes, fieldNames);
            CollectKeys(serverAttributes, fieldNames);
        }
        else
        {
            // Partial client uploads omit untouched fields; only compare fields supplied by the client.
            CollectKeys(clientAttributes, fieldNames);
        }

        var changes = new List<ReplicaConflictFieldChange>();
        foreach (var field in fieldNames)
        {
            var baseValue = TryGetPropertyCaseInsensitive(baseAttributes, field);
            var clientValue = TryGetPropertyCaseInsensitive(clientAttributes, field);
            var serverValue = TryGetPropertyCaseInsensitive(serverAttributes, field);

            if (ValuesEqual(clientValue, serverValue) &&
                (baseAttributes is null || ValuesEqual(baseValue, clientValue)))
            {
                continue;
            }

            bool changedOnClient;
            bool changedOnServer;
            if (baseAttributes is not null)
            {
                changedOnClient = !ValuesEqual(baseValue, clientValue);
                changedOnServer = !ValuesEqual(baseValue, serverValue);
            }
            else
            {
                changedOnClient = changedOnServer = !ValuesEqual(clientValue, serverValue);
            }

            changes.Add(new ReplicaConflictFieldChange
            {
                Field = field,
                BaseValue = baseValue,
                ClientValue = clientValue,
                ServerValue = serverValue,
                ChangedOnClient = changedOnClient,
                ChangedOnServer = changedOnServer,
            });
        }

        return changes.ToArray();
    }

    private static bool? ComputeGeometryChanged(JsonElement? clientState, JsonElement? serverState)
    {
        var clientGeometry = TryGetGeometry(clientState);
        var serverGeometry = TryGetGeometry(serverState);
        if (clientGeometry is null || serverGeometry is null)
        {
            return null;
        }

        return !ReplicaConflictClassifier.GeometriesEqual(clientGeometry.Value, serverGeometry.Value);
    }

    private static JsonElement? TryGetGeometry(JsonElement? state)
    {
        if (state is { ValueKind: JsonValueKind.Object } element &&
            element.TryGetProperty(GeometryProperty, out var geometry) &&
            geometry.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            return geometry;
        }

        return null;
    }

    private static JsonElement? TryGetObject(JsonElement? state, string property)
    {
        if (state is { ValueKind: JsonValueKind.Object } element &&
            element.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return value;
        }

        return null;
    }

    private static JsonElement? TryGetPropertyCaseInsensitive(JsonElement? container, string name)
    {
        if (container is not { ValueKind: JsonValueKind.Object } element)
        {
            return null;
        }

        if (element.TryGetProperty(name, out var exact))
        {
            return exact;
        }

        foreach (var property in element.EnumerateObject()
            .Where(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return property.Value;
        }

        return null;
    }

    private static void CollectKeys(JsonElement? attributes, SortedSet<string> fieldNames)
    {
        if (attributes is { ValueKind: JsonValueKind.Object } element)
        {
            foreach (var property in element.EnumerateObject())
            {
                fieldNames.Add(property.Name);
            }
        }
    }

    private static bool ValuesEqual(JsonElement? left, JsonElement? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return string.Equals(left.Value.GetRawText(), right.Value.GetRawText(), StringComparison.Ordinal);
    }
}
