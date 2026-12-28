// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Assets;

[Protocol(TestProtocols.Admin)]
public sealed class WorkProgrammeHardeningTests
{
    [UnitTest]
    public void GenerateDueDateCycles_FarFutureWindow_FastForwardsQuickly()
    {
        var schedule = new WorkProgrammeSchedule
        {
            Interval = 1,
            Unit = WorkProgrammeUnit.Days,
            Mode = WorkProgrammeMode.DueDate,
            CatchUpPolicy = WorkProgrammeCatchUpPolicy.Preview,
            AnchorDate = new DateOnly(1, 1, 1),
            DueTimeOfDay = new TimeOnly(9, 0),
            TimeZoneId = "America/New_York",
        };
        var window = new WorkProgrammeWindow(
            new DateTimeOffset(9999, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero),
            MaxCycles: 2);

        var sw = Stopwatch.StartNew();
        var result = WorkProgrammeCalendar.GenerateDueDateCycles(schedule, window);
        sw.Stop();

        result.Cycles.Should().HaveCount(2);
        result.Truncated.Should().BeTrue();
        result.Cycles[0].ScheduledDate.Should().Be(new DateOnly(9999, 1, 1));
        sw.ElapsedMilliseconds.Should().BeLessThan(500);
    }

    [UnitTest]
    public void GenerateDueDateCycles_CancelledToken_ThrowsOperationCanceledException()
    {
        var schedule = new WorkProgrammeSchedule
        {
            Interval = 1,
            Unit = WorkProgrammeUnit.Days,
            Mode = WorkProgrammeMode.DueDate,
            CatchUpPolicy = WorkProgrammeCatchUpPolicy.Preview,
            AnchorDate = new DateOnly(2026, 1, 1),
            DueTimeOfDay = new TimeOnly(9, 0),
            TimeZoneId = "UTC",
        };
        var window = new WorkProgrammeWindow(
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero),
            MaxCycles: 10);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => WorkProgrammeCalendar.GenerateDueDateCycles(schedule, window, cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }
}
