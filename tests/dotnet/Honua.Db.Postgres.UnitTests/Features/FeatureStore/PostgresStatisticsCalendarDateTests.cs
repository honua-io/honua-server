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
}
