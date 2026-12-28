// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Orchestration.Domain;

namespace Honua.Core.Tests.Features.Orchestration;

public sealed class CronExpressionTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("* * * * *")]
    [InlineData("0 0 * * *")]
    [InlineData("*/15 * * * *")]
    [InlineData("30 2 * * 0")]
    [InlineData("0 9-17 * * 1-5")]
    [InlineData("0 0 1 1 *")]
    public void Parse_AcceptsValidExpressions(string expression)
    {
        var parsed = CronExpression.Parse(expression);

        Assert.Equal(expression, parsed.Expression);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("")]
    [InlineData("* * * *")]
    [InlineData("60 * * * *")]
    [InlineData("* 24 * * *")]
    [InlineData("* * 0 * *")]
    [InlineData("* * * 13 *")]
    [InlineData("* * * * 8")]
    [InlineData("*/0 * * * *")]
    [InlineData("5-2 * * * *")]
    public void Parse_RejectsInvalidExpressions(string expression)
    {
        Assert.ThrowsAny<Exception>(() => CronExpression.Parse(expression));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_ReturnsNextMinuteForStarEverything()
    {
        var cron = CronExpression.Parse("* * * * *");
        var start = new DateTimeOffset(2026, 4, 16, 12, 30, 15, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 4, 16, 12, 31, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_RespectsHourAndMinute()
    {
        var cron = CronExpression.Parse("15 9 * * *");
        var start = new DateTimeOffset(2026, 4, 16, 10, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 4, 17, 9, 15, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_HandlesStepWildcard()
    {
        var cron = CronExpression.Parse("*/15 * * * *");
        var start = new DateTimeOffset(2026, 4, 16, 12, 7, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 4, 16, 12, 15, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("0/15 * * * *", 7, 15)]
    [InlineData("5/15 * * * *", 7, 20)]
    [InlineData("5/15 * * * *", 50, 5)]
    public void GetNextOccurrence_AppliesStepToStartValue(string expression, int startMinute, int expectedMinute)
    {
        var cron = CronExpression.Parse(expression);
        var start = new DateTimeOffset(2026, 4, 16, 12, startMinute, 0, TimeSpan.Zero);
        var expectedHour = expectedMinute < startMinute ? 13 : 12;

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.Equal(new DateTimeOffset(2026, 4, 16, expectedHour, expectedMinute, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_ReturnsNullForUnreachableSchedule()
    {
        // Feb 30 does not exist.
        var cron = CronExpression.Parse("0 0 30 2 *");
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.Null(next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_OrsDayOfMonthAndDayOfWeek_WhenBothRestricted()
    {
        // "At 00:00 on day-of-month 1 or on Sunday" — POSIX OR semantics.
        // After Apr 16, 2026 (Thursday) the next firing should be the earliest of Sunday
        // Apr 19 or the 1st of the next month. Sunday Apr 19 wins.
        var cron = CronExpression.Parse("0 0 1 * 0");
        var start = new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 4, 19, 0, 0, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_OrsDayOfMonthAndDayOfWeek_SelectsFirstOfMonthWhenCloser()
    {
        // After Sunday Apr 26, 2026 the next occurrence should be May 1 (DOM match)
        // before the following Sunday May 3 (DOW match).
        var cron = CronExpression.Parse("0 0 1 * 0");
        var start = new DateTimeOffset(2026, 4, 26, 12, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_UsesIntersection_WhenDayOfWeekWildcarded()
    {
        // DOW unrestricted (*) ⇒ plain AND semantics: require DOM == 15 regardless of weekday.
        var cron = CronExpression.Parse("0 0 15 * *");
        var start = new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 5, 15, 0, 0, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_FindsLeapDayScheduleAcrossMultiYearGap()
    {
        var cron = CronExpression.Parse("0 0 29 2 *");
        var start = new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_FindsLeapDayScheduleFromLeapYear()
    {
        var cron = CronExpression.Parse("0 0 29 2 *");
        var start = new DateTimeOffset(2028, 2, 28, 0, 0, 0, TimeSpan.Zero);

        var next = cron.GetNextOccurrence(start, TimeZoneInfo.Utc);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero), next);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_DuringSpringForwardGap_RunsAtFirstValidInstant()
    {
        // During spring forward (2:00 AM -> 3:00 AM), daily 02:30 lands in the gap and fires at
        // the first valid instant (03:00 PDT) instead of skipping the day.
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var cron = CronExpression.Parse("30 2 * * *");
        var start = new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.FromHours(-8));

        var next = cron.GetNextOccurrence(start, tz);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 3, 0, 0, TimeSpan.FromHours(-7)).ToUniversalTime(), next);
        var following = cron.GetNextOccurrence(next!.Value, tz);
        Assert.Equal(new DateTimeOffset(2026, 3, 9, 2, 30, 0, TimeSpan.FromHours(-7)).ToUniversalTime(), following);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_UsesFirstOccurrence_DuringFallBackOverlap()
    {
        // America/Los_Angeles falls back on 2026-11-01: 2:00 AM → 1:00 AM.
        // "30 1 * * *" (daily at 01:30) on Nov 1 is ambiguous: 01:30 PDT (-7) and 01:30 PST (-8).
        // Standard cron fires the first occurrence (PDT, offset -7, earlier UTC).
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var cron = CronExpression.Parse("30 1 * * *");
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(-7));

        var next = cron.GetNextOccurrence(start, tz);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-7)).ToUniversalTime(), next);
        var following = cron.GetNextOccurrence(next!.Value, tz);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 1, 30, 0, TimeSpan.FromHours(-8)).ToUniversalTime(), following);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_PublishedInRepeatedHour_UsesRemainingOccurrence()
    {
        // Published at 01:10 PST (-8, 09:10 UTC) during the repeated hour; 01:30 PDT (-7) is already past.
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var cron = CronExpression.Parse("30 1 * * *");
        var publishedAt = new DateTimeOffset(2026, 11, 1, 1, 10, 0, TimeSpan.FromHours(-8));

        var next = cron.GetNextOccurrence(publishedAt, tz);

        Assert.NotNull(next);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-8)).ToUniversalTime(), next);
        var following = cron.GetNextOccurrence(next!.Value, tz);
        Assert.Equal(new DateTimeOffset(2026, 11, 2, 1, 30, 0, TimeSpan.FromHours(-8)).ToUniversalTime(), following);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void GetNextOccurrence_HourlyDuringFallBackOverlap_FiresBothOccurrences()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var cron = CronExpression.Parse("0 * * * *");
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(-7));

        var first = cron.GetNextOccurrence(start, tz);
        var second = cron.GetNextOccurrence(first!.Value, tz);
        var third = cron.GetNextOccurrence(second!.Value, tz);

        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 0, 0, TimeSpan.FromHours(-7)).ToUniversalTime(), first);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 1, 0, 0, TimeSpan.FromHours(-8)).ToUniversalTime(), second);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 2, 0, 0, TimeSpan.FromHours(-8)).ToUniversalTime(), third);
    }
}
