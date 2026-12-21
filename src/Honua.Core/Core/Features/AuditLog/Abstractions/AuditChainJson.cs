// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.AuditLog.Abstractions;

internal static class AuditChainJson
{
    public static string? GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var element)
           && element.ValueKind == JsonValueKind.String
           && element.GetString() is { Length: > 0 } value
            ? value
            : null;

    public static long? GetInt64(JsonElement root, string name)
        => root.TryGetProperty(name, out var element)
           && element.ValueKind == JsonValueKind.Number
           && element.TryGetInt64(out var value)
            ? value
            : null;
}
