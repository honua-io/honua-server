// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Assets;

public static class WorkProgrammeCalendar
{
    public const int MaxIntervalDays = 3650;
    public const int MaxIntervalWeeks = 520;
    public const int MaxIntervalMonths = 120;
    private const int DaysPerWeek = 7;
    private const int DstGapSearchMinutes = 180;

    public static IReadOnlyList<AssetFieldError> Validate(WorkProgrammeSchedule schedule)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        var errors = new List<AssetFieldError>();
        ValidateUnitAndInterval(schedule, errors);

        if (!WorkProgrammeMode.IsValid(schedule.Mode))
        {
            errors.Add(new AssetFieldError("mode", $"mode must be one of: {string.Join(", ", WorkProgrammeMode.All)}."));
        }

        if (!WorkProgrammeCatchUpPolicy.IsValid(schedule.CatchUpPolicy))
        {
            errors.Add(new AssetFieldError("catchUpPolicy", $"catchUpPolicy must be one of: {string.Join(", ", WorkProgrammeCatchUpPolicy.All)}."));
        }

        if (string.IsNullOrWhiteSpace(schedule.TimeZoneId) || !TimeZoneInfo.TryFindSystemTimeZoneById(schedule.TimeZoneId, out _))
        {
            errors.Add(new AssetFieldError("timeZoneId", "timeZoneId must be a valid system IANA time zone identifier."));
        }

        if (schedule.EndDate is { } endDate && endDate < schedule.AnchorDate)
        {
            errors.Add(new AssetFieldError("endDate", "endDate must be on or after anchorDate."));
        }

        return errors;
    }

    public static DateOnly ComputeDueDate(WorkProgrammeSchedule schedule, int cycleIndex)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentOutOfRangeException.ThrowIfNegative(cycleIndex);

        if (schedule.Interval <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(schedule), schedule.Interval, "Interval must be positive.");
        }

        var offset = checked(cycleIndex * schedule.Interval);
        return schedule.Unit switch
        {
            WorkProgrammeUnit.Days => schedule.AnchorDate.AddDays(offset),
            WorkProgrammeUnit.Weeks => schedule.AnchorDate.AddDays(checked(offset * DaysPerWeek)),
            // DateOnly.AddMonths always derives from anchorDate, so month-end clamping never drifts across cycles.
            WorkProgrammeUnit.Months => schedule.AnchorDate.AddMonths(offset),
            _ => throw new ArgumentException($"Unsupported recurrence unit '{schedule.Unit}'.", nameof(schedule)),
        };
    }

    public static DateTimeOffset ResolveDueAtUtc(DateOnly localDate, TimeOnly localTime, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        var local = DateTime.SpecifyKind(localDate.ToDateTime(localTime), DateTimeKind.Unspecified);
        if (timeZone.IsInvalidTime(local))
        {
            local = AdvancePastDstGap(local, timeZone);
        }

        var offset = timeZone.IsAmbiguousTime(local)
            // Select the earliest (pre-transition) instant during fall-back overlap.
            ? timeZone.GetAmbiguousTimeOffsets(local).Max()
            : timeZone.GetUtcOffset(local);

        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    public static WorkProgrammeCycleWindow GenerateDueDateCycles(
        WorkProgrammeSchedule schedule,
        WorkProgrammeWindow window,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(window);

        EnsureValidSchedule(schedule);
        if (!string.Equals(schedule.Mode, WorkProgrammeMode.DueDate, StringComparison.Ordinal))
        {
            throw new ArgumentException("Only due_date programmes can generate fixed future cycle windows.", nameof(schedule));
        }

        if (window.EndUtc < window.StartUtc)
        {
            throw new ArgumentException("Window end must be on or after window start.", nameof(window));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(window.MaxCycles);

        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        return CollectDueDateCycles(new DueDateCycleQuery(schedule, window, timeZone), cancellationToken);
    }

    public static WorkProgrammeCycle? ComputeNextCompletionCycle(
        WorkProgrammeSchedule schedule,
        DateTimeOffset acceptedCompletedAtUtc,
        int completedCycleIndex)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentOutOfRangeException.ThrowIfNegative(completedCycleIndex);

        EnsureValidSchedule(schedule);
        if (!string.Equals(schedule.Mode, WorkProgrammeMode.Completion, StringComparison.Ordinal))
        {
            throw new ArgumentException("Completion-anchored cycles require mode 'completion'.", nameof(schedule));
        }

        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
        var completionLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(acceptedCompletedAtUtc, timeZone).DateTime);
        var anchored = schedule with { AnchorDate = completionLocalDate };
        var nextDate = ComputeDueDate(anchored, 1);

        if (schedule.EndDate is { } endDate && nextDate > endDate)
        {
            return null;
        }

        var nextIndex = checked(completedCycleIndex + 1);
        return new WorkProgrammeCycle
        {
            CycleIndex = nextIndex,
            ScheduledDate = nextDate,
            DueAtUtc = ResolveDueAtUtc(nextDate, schedule.DueTimeOfDay, timeZone),
            CycleKey = WorkProgrammeCycleKey.ForCompletion(nextIndex, nextDate),
        };
    }

    private readonly record struct DueDateCycleQuery(
        WorkProgrammeSchedule Schedule,
        WorkProgrammeWindow Window,
        TimeZoneInfo TimeZone);

    private static WorkProgrammeCycleWindow CollectDueDateCycles(
        DueDateCycleQuery query,
        CancellationToken cancellationToken)
    {
        var cycles = new List<WorkProgrammeCycle>();
        var truncated = false;
        var startIndex = EstimateStartIndex(query.Schedule, query.Window.StartUtc);
        for (var index = startIndex; ; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryComputeDueDate(query.Schedule, index) is not { } date
                || (query.Schedule.EndDate is { } endDate && date > endDate))
            {
                break;
            }

            var dueAtUtc = ResolveDueAtUtc(date, query.Schedule.DueTimeOfDay, query.TimeZone);
            if (dueAtUtc > query.Window.EndUtc) break;
            if (dueAtUtc < query.Window.StartUtc) continue;
            if (cycles.Count >= query.Window.MaxCycles)
            {
                truncated = true;
                break;
            }

            cycles.Add(CreateDueDateCycle(index, date, dueAtUtc));
        }

        return new WorkProgrammeCycleWindow { Cycles = cycles, Truncated = truncated };
    }

    private static int EstimateStartIndex(WorkProgrammeSchedule schedule, DateTimeOffset startUtc)
    {
        var targetDate = DateOnly.FromDateTime(startUtc.UtcDateTime);
        // Subtract a 2-day safety margin so DST transitions, leap years, and month-end clamping never skip a cycle.
        var daysDelta = targetDate.DayNumber - schedule.AnchorDate.DayNumber - 2;
        if (daysDelta <= 0)
        {
            return 0;
        }

        var stepDays = schedule.Unit switch
        {
            WorkProgrammeUnit.Days => (double)schedule.Interval,
            WorkProgrammeUnit.Weeks => schedule.Interval * (double)DaysPerWeek,
            // Use 31 days per month as a conservative upper bound so the estimate never overshoots.
            _ => schedule.Interval * 31d,
        };

        var estimated = (int)Math.Floor(daysDelta / stepDays);
        return Math.Max(0, estimated);
    }

    private static WorkProgrammeCycle CreateDueDateCycle(int index, DateOnly date, DateTimeOffset dueAtUtc) => new()
    {
        CycleIndex = index,
        ScheduledDate = date,
        DueAtUtc = dueAtUtc,
        CycleKey = WorkProgrammeCycleKey.ForDueDate(date),
    };

    private static void ValidateUnitAndInterval(WorkProgrammeSchedule schedule, List<AssetFieldError> errors)
    {
        if (schedule.Interval <= 0)
        {
            errors.Add(new AssetFieldError("interval", "interval must be a positive integer."));
        }

        if (!WorkProgrammeUnit.IsValid(schedule.Unit))
        {
            errors.Add(new AssetFieldError("unit", $"unit must be one of: {string.Join(", ", WorkProgrammeUnit.All)}."));
            return;
        }

        var maxInterval = schedule.Unit switch
        {
            WorkProgrammeUnit.Days => MaxIntervalDays,
            WorkProgrammeUnit.Weeks => MaxIntervalWeeks,
            _ => MaxIntervalMonths,
        };

        if (schedule.Interval > maxInterval)
        {
            errors.Add(new AssetFieldError("interval", $"interval must be at most {maxInterval} for unit '{schedule.Unit}'."));
        }
    }

    private static void EnsureValidSchedule(WorkProgrammeSchedule schedule)
    {
        var errors = Validate(schedule);
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid work programme schedule: {errors[0].Field} - {errors[0].Message}", nameof(schedule));
        }
    }

    private static DateOnly? TryComputeDueDate(WorkProgrammeSchedule schedule, int cycleIndex)
    {
        try
        {
            return ComputeDueDate(schedule, cycleIndex);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static DateTime AdvancePastDstGap(DateTime local, TimeZoneInfo timeZone)
    {
        var previous = local;
        for (var minute = 1; minute <= DstGapSearchMinutes; minute++)
        {
            var candidate = local.AddMinutes(minute);
            if (!timeZone.IsInvalidTime(candidate))
            {
                return FindFirstValidInstant(previous, candidate, timeZone);
            }

            previous = candidate;
        }

        throw new InvalidOperationException($"Unable to resolve DST gap for '{local:O}' in time zone '{timeZone.Id}'.");
    }

    private static DateTime FindFirstValidInstant(DateTime invalid, DateTime valid, TimeZoneInfo timeZone)
    {
        var low = invalid.Ticks;
        var high = valid.Ticks;
        while (high - low > 1)
        {
            var mid = low + ((high - low) / 2);
            if (timeZone.IsInvalidTime(new DateTime(mid, valid.Kind)))
            {
                low = mid;
            }
            else
            {
                high = mid;
            }
        }

        return new DateTime(high, valid.Kind);
    }
}
