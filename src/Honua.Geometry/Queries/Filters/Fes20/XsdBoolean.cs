// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters.Fes20;

internal static class XsdBoolean
{
    // xsd:boolean writes false as "false" or "0", and true as "true" or "1".
    public static bool IsFalse(string? value) => ParseOrNull(value) == false;

    public static bool? ParseOrNull(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => null
    };
}
