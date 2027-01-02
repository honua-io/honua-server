// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Infrastructure.Crs;

// The code lists of the embedded CRS tables, such as "4326,4979-4985".
internal static class CrsCodeRanges
{
    public static IEnumerable<int> Expand(string ranges)
    {
        foreach (var range in ranges.Split(','))
        {
            var bounds = range.Split('-');
            var first = int.Parse(bounds[0], CultureInfo.InvariantCulture);
            var last = int.Parse(bounds[^1], CultureInfo.InvariantCulture);
            for (var code = first; code <= last; code++)
            {
                yield return code;
            }
        }
    }
}
