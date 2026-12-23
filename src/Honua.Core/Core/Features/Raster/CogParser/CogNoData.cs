// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.CogParser;

public static class CogNoData
{
    public static double? ParseFinite(CogMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!double.TryParse(metadata.NoData, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        // Decoded float32 samples carry the tag rounded to float32 precision.
        var narrowed = metadata.PixelType.Equals("float32", StringComparison.OrdinalIgnoreCase) ? (float)value : value;
        return double.IsFinite(narrowed) ? narrowed : null;
    }

    public static bool Matches(double sample, double noData)
        => BitConverter.DoubleToInt64Bits(sample + 0d) == BitConverter.DoubleToInt64Bits(noData + 0d);
}
