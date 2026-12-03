// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;

// The extension records which flags the source advertised. The display metadata holds their values.
public static class GeoServicesDimensionDeclarations
{
    public const string ExtensionKey = "esri-runtime:declaredDimensions";
    public const string HasZ = "hasZ";
    public const string HasM = "hasM";

    public static IReadOnlyDictionary<string, JsonElement> FromSource(bool? hasZ, bool? hasM)
    {
        var names = new List<string>(2);
        if (hasZ.HasValue)
        {
            names.Add(HasZ);
        }
        if (hasM.HasValue)
        {
            names.Add(HasM);
        }
        return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [ExtensionKey] = JsonSerializer.SerializeToElement(names.ToArray(), MetadataV2JsonContext.Default.StringArray)
        };
    }

    public static bool? Project(MetadataV2Object resource, string name, bool enabled)
    {
        if (enabled)
        {
            return true;
        }
        var declared = resource.Extensions.TryGetValue(ExtensionKey, out var names)
            && names.ValueKind == JsonValueKind.Array
            && names.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals(name));
        return declared ? false : null;
    }
}
