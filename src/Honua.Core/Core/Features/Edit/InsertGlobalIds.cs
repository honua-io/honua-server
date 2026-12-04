// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Edit;

// Insert-time global IDs shared by every edit protocol. Writers never generate them, so each
// inserted row stores the supplied ID in canonical lowercase form or a new one.
public static class InsertGlobalIds
{
    // The ID to store for an inserted row: the supplied one, normalised, or a new UUID.
    public static string Resolve(object? supplied)
        => supplied is null ? Guid.NewGuid().ToString("D") : Normalize(supplied);

    // Every row inserted into a layer with a GlobalID field stores one, whichever protocol created it.
    public static FeatureEditBatch Stamp(MetadataV2Object resource, FeatureEditBatch batch)
    {
        if (resource.Editing?.GlobalIdField is not { Length: > 0 } fieldName)
        {
            return batch;
        }

        var name = EditorTrackingFields.CanonicalName(resource, fieldName);
        return EditorTrackingBatch.Map(batch, (feature, insert) => insert ? WithGlobalId(feature, name) : feature);
    }

    private static Feature WithGlobalId(Feature feature, string name)
    {
        var suppliedKey = feature.Attributes.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
        var supplied = suppliedKey is null ? null : feature.Attributes[suppliedKey];
        var attributes = suppliedKey is null ? feature.Attributes : feature.Attributes.Remove(suppliedKey);
        var usable = supplied is string text && string.IsNullOrWhiteSpace(text) ? null : supplied;
        return feature with { Attributes = attributes.SetItem(name, Resolve(usable)) };
    }

    // Lowercase hyphenated form of a GUID value; other text passes through.
    public static string Normalize(object value)
    {
        if (value is Guid guid)
        {
            return guid.ToString("D");
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        return Guid.TryParse(text, out var parsed) ? parsed.ToString("D") : text ?? Guid.NewGuid().ToString("D");
    }
}
