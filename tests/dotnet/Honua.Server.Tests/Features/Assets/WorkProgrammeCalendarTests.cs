// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Assets;

[Protocol(TestProtocols.Admin)]
public sealed class WorkProgrammeCalendarTests
{
    private const string NewYorkTimeZone = "America/New_York";

    [UnitTest]
    public void Validate_ValidSchedule_ReturnsNoErrors()
    {
        var schedule = NewSchedule();

        WorkProgrammeCalendar.Validate(schedule).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(0, WorkProgrammeUnit.Days, "interval")]
    [InlineData(-3, WorkProgrammeUnit.Weeks, "interval")]
    [InlineData(WorkProgrammeCalendar.MaxIntervalDays + 1, WorkProgrammeUnit.Days, "interval")]
    [InlineData(WorkProgrammeCalendar.MaxIntervalWeeks + 1, WorkProgrammeUnit.Weeks, "interval")]
    [InlineData(WorkProgrammeCalendar.MaxIntervalMonths + 1, WorkProgrammeUnit.Months, "interval")]
    public void Validate_InvalidInterval_ReportsIntervalError(int interval, string unit, string expectedField)
    {
        var schedule = NewSchedule() with { Interval = interval, Unit = unit };

        WorkProgrammeCalendar.Validate(schedule).Should().Contain(e => e.Field == expectedField);
    }

    [UnitTest]
    public void Validate_InvalidEnumsTimeZoneAndEndDate_ReportsEachFieldError()
    {
        var schedule = NewSchedule() with
        {
            Unit = "years",
            Mode = "manual",
            CatchUpPolicy = "skip_all",
            TimeZoneId = "Invalid/No_Such_Zone",
            EndDate = new DateOnly(2026, 1, 1),
        };

        var fields = WorkProgrammeCalendar.Validate(schedule).Select(e => e.Field).ToArray();
        fields.Should().Contain(["unit", "mode", "catchUpPolicy", "timeZoneId", "endDate"]);
    }

    [UnitTest]
    public void ComputeDueDate_MonthlyAnchorAtMonthEnd_ClampsWithoutDrift()
    {
        var schedule = NewSchedule() with
        {
            AnchorDate = new DateOnly(2026, 1, 31),
            Interval = 1,
            Unit = WorkProgrammeUnit.Months,
        };

        WorkProgrammeCalendar.ComputeDueDate(schedule, 0).Should().Be(new DateOnly(2026, 1, 31));
        WorkProgrammeCalendar.ComputeDueDate(schedule, 1).Should().Be(new DateOnly(2026, 2, 28));
        WorkProgrammeCalendar.ComputeDueDate(schedule, 2).Should().Be(new DateOnly(2026, 3, 31));
        WorkProgrammeCalendar.ComputeDueDate(schedule, 3).Should().Be(new DateOnly(2026, 4, 30));
    }

    [UnitTest]
    public void ComputeDueDate_LeapYearFebruary_ClampsToLeapDayThenRestoresAnchor()
    {
        var schedule = NewSchedule() with
        {
            AnchorDate = new DateOnly(2024, 1, 31),
            Interval = 1,
            Unit = WorkProgrammeUnit.Months,
        };

        WorkProgrammeCalendar.ComputeDueDate(schedule, 1).Should().Be(new DateOnly(2024, 2, 29));
        WorkProgrammeCalendar.ComputeDueDate(schedule, 2).Should().Be(new DateOnly(2024, 3, 31));
    }

    [UnitTest]
    public void ComputeDueDate_DaysAndWeeks_UsesExactMultiplesOfAnchor()
    {
        var daily = NewSchedule() with { AnchorDate = new DateOnly(2026, 6, 1), Interval = 10, Unit = WorkProgrammeUnit.Days };
        var weekly = NewSchedule() with { AnchorDate = new DateOnly(2026, 6, 1), Interval = 2, Unit = WorkProgrammeUnit.Weeks };

        WorkProgrammeCalendar.ComputeDueDate(daily, 3).Should().Be(new DateOnly(2026, 7, 1));
        WorkProgrammeCalendar.ComputeDueDate(weekly, 2).Should().Be(new DateOnly(2026, 6, 29));
    }

    [UnitTest]
    public void ResolveDueAtUtc_DstSpringForwardGap_AdvancesToFirstValidLocalTime()
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(NewYorkTimeZone);

        var resolved = WorkProgrammeCalendar.ResolveDueAtUtc(
            new DateOnly(2026, 3, 8),
            new TimeOnly(2, 30),
            timeZone);

        // Spring-forward jumps 02:00 EST directly to 03:00 EDT (07:00Z).
        resolved.Should().Be(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void ResolveDueAtUtc_DstSpringForwardGapWithSubMinuteTime_ResolvesToTransitionStart()
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(NewYorkTimeZone);

        var resolved = WorkProgrammeCalendar.ResolveDueAtUtc(
            new DateOnly(2026, 3, 8),
            new TimeOnly(2, 30, 45, 500),
            timeZone);

        resolved.Should().Be(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void ResolveDueAtUtc_DstFallBackOverlap_SelectsEarliestInstant()
    {
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(NewYorkTimeZone);

        var resolved = WorkProgrammeCalendar.ResolveDueAtUtc(
            new DateOnly(2026, 11, 1),
            new TimeOnly(1, 30),
            timeZone);

        // 01:30 EDT (UTC-4 = 05:30Z) precedes 01:30 EST (UTC-5 = 06:30Z).
        resolved.Should().Be(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void GenerateDueDateCycles_EndDateAndMaxCycles_BoundsOutputAndSetsTruncated()
    {
        var schedule = NewSchedule() with
        {
            AnchorDate = new DateOnly(2026, 1, 1),
            DueTimeOfDay = new TimeOnly(9, 0),
            Interval = 1,
            Unit = WorkProgrammeUnit.Weeks,
            TimeZoneId = "UTC",
            EndDate = new DateOnly(2026, 1, 20),
        };
        var window = new WorkProgrammeWindow(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
            MaxCycles: 2);

        var bounded = WorkProgrammeCalendar.GenerateDueDateCycles(schedule, window);
        bounded.Truncated.Should().BeTrue();
        bounded.Cycles.Select(c => c.CycleKey).Should().Equal("due:2026-01-01", "due:2026-01-08");

        var full = WorkProgrammeCalendar.GenerateDueDateCycles(schedule, window with { MaxCycles = 10 });
        full.Truncated.Should().BeFalse();
        full.Cycles.Select(c => c.CycleKey).Should().Equal("due:2026-01-01", "due:2026-01-08", "due:2026-01-15");
    }

    [UnitTest]
    public void GenerateDueDateCycles_CompletionMode_ThrowsArgumentException()
    {
        var schedule = NewSchedule() with { Mode = WorkProgrammeMode.Completion };
        var window = new WorkProgrammeWindow(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
            MaxCycles: 5);

        var act = () => WorkProgrammeCalendar.GenerateDueDateCycles(schedule, window);

        act.Should().Throw<ArgumentException>();
    }

    [UnitTest]
    public void ComputeNextCompletionCycle_UsesAcceptedCompletionLocalDateAndRespectsEndDate()
    {
        var schedule = NewSchedule() with
        {
            Mode = WorkProgrammeMode.Completion,
            Interval = 14,
            Unit = WorkProgrammeUnit.Days,
            DueTimeOfDay = new TimeOnly(17, 0),
            TimeZoneId = NewYorkTimeZone,
            EndDate = new DateOnly(2026, 6, 20),
        };

        // 01:30Z is still the previous local evening (21:30 EDT) in America/New_York.
        var acceptedAtUtc = new DateTimeOffset(2026, 6, 2, 1, 30, 0, TimeSpan.Zero);
        var next = WorkProgrammeCalendar.ComputeNextCompletionCycle(schedule, acceptedAtUtc, completedCycleIndex: 0);

        next.Should().NotBeNull();
        next!.CycleIndex.Should().Be(1);
        next.ScheduledDate.Should().Be(new DateOnly(2026, 6, 15));
        next.CycleKey.Should().Be("cmp:1:2026-06-15");
        next.DueAtUtc.Should().Be(new DateTimeOffset(2026, 6, 15, 21, 0, 0, TimeSpan.Zero));

        var afterEnd = WorkProgrammeCalendar.ComputeNextCompletionCycle(
            schedule,
            new DateTimeOffset(2026, 6, 10, 15, 0, 0, TimeSpan.Zero),
            completedCycleIndex: 1);
        afterEnd.Should().BeNull();
    }

    [UnitTest]
    public void CycleKey_IsDeterministicAndSerializesViaAssetsJsonContext()
    {
        var keyA = WorkProgrammeCycleKey.ForDueDate(new DateOnly(2026, 7, 4));
        var keyB = WorkProgrammeCycleKey.ForDueDate(new DateOnly(2026, 7, 4));
        keyA.Should().Be(keyB).And.Be("due:2026-07-04");

        var preview = new WorkProgrammePreview
        {
            ProgrammeId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ExpectedVersion = 3,
            AsOfUtc = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero),
            ScheduledCycles =
            [
                new WorkProgrammeCycle
                {
                    CycleIndex = 0,
                    ScheduledDate = new DateOnly(2026, 7, 4),
                    DueAtUtc = new DateTimeOffset(2026, 7, 4, 21, 0, 0, TimeSpan.Zero),
                    CycleKey = keyA,
                },
            ],
            MissedCycleCount = 0,
            Truncated = false,
            Warnings = [],
        };

        var json = JsonSerializer.Serialize(preview, AssetsJsonContext.Default.WorkProgrammePreview);
        var roundTrip = JsonSerializer.Deserialize(json, AssetsJsonContext.Default.WorkProgrammePreview);
        roundTrip.Should().BeEquivalentTo(preview);
    }

    private static WorkProgrammeSchedule NewSchedule() => new()
    {
        Interval = 1,
        Unit = WorkProgrammeUnit.Months,
        Mode = WorkProgrammeMode.DueDate,
        CatchUpPolicy = WorkProgrammeCatchUpPolicy.Preview,
        AnchorDate = new DateOnly(2026, 5, 1),
        DueTimeOfDay = new TimeOnly(17, 0),
        TimeZoneId = NewYorkTimeZone,
    };
}
