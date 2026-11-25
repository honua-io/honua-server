// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Serialization;

public static class JsonElementHelpers
{
    public static string? ReadStringProperty(JsonElement element, string propertyName)
    {
        ArgumentNullException.ThrowIfNull(propertyName);

        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }
}
