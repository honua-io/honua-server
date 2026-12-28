// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal static class StatisticsValueConverter
{
    public static object? Convert(object value)
    {
        return value switch
        {
            decimal d when d == decimal.Truncate(d) && d is >= long.MinValue and <= long.MaxValue => (long)d,
            decimal d when d == decimal.Truncate(d) => d,
            decimal d => System.Convert.ToDouble(d, CultureInfo.InvariantCulture),
            long l => l,
            int i => (long)i,
            short s => (long)s,
            byte b => (long)b,
            bool b => b,
            double d => d,
            float f => (double)f,
            string s => s,
            DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            TimeOnly time => ExactAttributeValues.FormatTime(time),
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt,
                dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind)),
            DateTimeOffset dto => dto,
            // Pass arrays through untouched so spatial-join carry fields
            // (array_agg(text) → string[]) reach the JSON serializer as real
            // collections instead of getting stringified to "System.String[]".
            Array arr => arr,
            _ => value.ToString()
        };
    }
}
