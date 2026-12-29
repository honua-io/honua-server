// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Infrastructure.Rendering;

internal static partial class ExpressionEvaluator
{
    internal static readonly FrozenSet<string> SupportedOperators = new[]
    {
        "get",
        "has",
        "zoom",
        "!",
        "case",
        "match",
        "step",
        "interpolate",
        "literal",
        "to-string",
        "to-number",
        "typeof",
        "concat",
        "downcase",
        "in",
        "index-of",
        "length",
        "slice",
        "==",
        "!=",
        "<",
        ">",
        "<=",
        ">=",
        "all",
        "any",
        "coalesce",
        "+",
        "-",
        "*",
        "/",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly FrozenSet<string> SupportedInterpolationTypes = new[]
    {
        "linear",
        "exponential",
        "cubic-bezier",
    }.ToFrozenSet(StringComparer.Ordinal);
}
