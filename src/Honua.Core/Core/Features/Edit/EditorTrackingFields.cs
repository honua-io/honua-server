// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

public readonly record struct EditorTrackingStamp(
    EditPrincipal Principal,
    DateTimeOffset UtcNow,
    Func<MetadataV2FieldType?, DateTimeOffset, object> FormatTimestamp);

public static class EditorTrackingFields
{
    public static IReadOnlyDictionary<string, object?> OmitClientValues(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes)
    {
        var names = Names(resource);
        if (!attributes.Keys.Any(names.Contains))
        {
            return attributes;
        }

        return attributes.Where(entry => !names.Contains(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
    }

    public static void StampInsert(
        MetadataV2Object resource,
        IDictionary<string, object?> attributes,
        EditorTrackingStamp stamp)
    {
        if (resource.Editing is not { } editing)
        {
            return;
        }

        SetUser(resource, attributes, (editing.CreatorField, stamp.Principal.Name));
        SetUser(resource, attributes, (editing.EditorField, stamp.Principal.Name));
        SetTime(resource, attributes, (editing.CreatedAtField, stamp));
        SetTime(resource, attributes, (editing.UpdatedAtField, stamp));
    }

    public static void StampUpdate(
        MetadataV2Object resource,
        IDictionary<string, object?> attributes,
        EditorTrackingStamp stamp)
    {
        if (resource.Editing is not { } editing)
        {
            return;
        }

        SetUser(resource, attributes, (editing.EditorField, stamp.Principal.Name));
        SetTime(resource, attributes, (editing.UpdatedAtField, stamp));
    }

    public static HashSet<string> Names(MetadataV2Object resource)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (resource.Editing is { } editing)
        {
            foreach (var name in new[] { editing.CreatorField, editing.CreatedAtField, editing.EditorField, editing.UpdatedAtField })
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }
        }
        return names;
    }

    private static void SetUser(
        MetadataV2Object resource,
        IDictionary<string, object?> attributes,
        (string? Field, string? User) value)
    {
        if (!string.IsNullOrWhiteSpace(value.Field))
        {
            attributes[FindField(resource, value.Field)?.Name ?? value.Field] = value.User;
        }
    }

    private static void SetTime(
        MetadataV2Object resource,
        IDictionary<string, object?> attributes,
        (string? Field, EditorTrackingStamp Stamp) value)
    {
        if (string.IsNullOrWhiteSpace(value.Field))
        {
            return;
        }

        var field = FindField(resource, value.Field);
        attributes[field?.Name ?? value.Field] = value.Stamp.FormatTimestamp(field?.Type, value.Stamp.UtcNow);
    }

    private static MetadataV2Field? FindField(MetadataV2Object resource, string name)
        => resource.SchemaFields.FirstOrDefault(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
