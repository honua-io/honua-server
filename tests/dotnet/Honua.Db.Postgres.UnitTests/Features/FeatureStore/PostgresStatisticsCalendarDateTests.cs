// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresStatisticsCalendarDateTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("en-GB")]
    [InlineData("ja-JP")]
    public void Statistics_CalendarDatesRemainIsoAcrossCultures(string culture)
    {
        var convert = StatisticsValueConverter.Convert;
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            convert(new DateOnly(2026, 1, 11)).Should().Be("2026-01-11");
            convert(new DateOnly(2024, 2, 29)).Should().Be("2024-02-29");
            var timestamp = new DateTimeOffset(2026, 1, 11, 23, 45, 0, TimeSpan.FromHours(14));
            convert(timestamp).Should().Be(timestamp);
            convert(1963L).Should().Be(1963L);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Statistics_WholeDecimalAboveDoublePrecision_StaysExact()
    {
        const decimal beyondSafeInt = 9_007_199_254_740_993m;
        const decimal beyondInt64 = 18_446_744_073_709_551_614m;

        StatisticsValueConverter.Convert(beyondSafeInt).Should().BeOfType<long>().Which.Should().Be(9_007_199_254_740_993L);
        StatisticsValueConverter.Convert(beyondInt64).Should().BeOfType<decimal>().Which.Should().Be(beyondInt64);
        StatisticsValueConverter.Convert(2.5m).Should().BeOfType<double>().Which.Should().Be(2.5d);
    }
}
