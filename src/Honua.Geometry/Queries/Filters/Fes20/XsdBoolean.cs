// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Queries.Filters.Fes20;

internal static class XsdBoolean
{
    // xsd:boolean writes false as "false" or "0".
    public static bool IsFalse(string? value)
        => value?.Trim() is { } text && (text == "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase));
}
