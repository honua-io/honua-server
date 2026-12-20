// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;

namespace Honua.Protocols.SensorThings.Services;

internal static class StaProjection
{
    public static JsonObject ProjectEntity(JsonObject entity, IReadOnlyList<string> members)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(members);

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            keep.Add(member);
            keep.Add($"{member}@iot.navigationLink");
        }

        var projected = new JsonObject();
        foreach (var property in entity.ToArray())
        {
            if (!keep.Contains(property.Key))
            {
                continue;
            }

            projected[property.Key] = property.Value?.DeepClone();
        }

        foreach (var member in members.Where(member => member.Contains('/', StringComparison.Ordinal)))
        {
            CopyNestedMember(entity, projected, member);
        }

        return projected;
    }

    private static void CopyNestedMember(JsonObject entity, JsonObject projected, string member)
    {
        var parts = member.Split('/');
        JsonNode? source = entity;
        for (var index = 0; index < parts.Length; index++)
        {
            if (source is not JsonObject complex || !complex.TryGetPropertyValue(parts[index], out source))
            {
                return;
            }

            if (source is null)
            {
                WriteNestedValue(projected, parts.AsSpan(0, index + 1), null);
                return;
            }
        }

        WriteNestedValue(projected, parts, source?.DeepClone());
    }

    private static void WriteNestedValue(JsonObject projected, ReadOnlySpan<string> parts, JsonNode? value)
    {
        var target = projected;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (target[parts[index]] is not JsonObject nested)
            {
                nested = new JsonObject();
                target[parts[index]] = nested;
            }

            target = nested;
        }

        target[parts[^1]] = value;
    }
}
