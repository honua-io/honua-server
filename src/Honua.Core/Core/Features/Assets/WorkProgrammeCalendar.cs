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

    public static WorkProgrammeCycleWindow GenerateDueDateCycles(WorkProgrammeSchedule schedule, WorkProgrammeWindow window)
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
        return CollectDueDateCycles(schedule, window, timeZone);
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

    private static WorkProgrammeCycleWindow CollectDueDateCycles(
        WorkProgrammeSchedule schedule,
        WorkProgrammeWindow window,
        TimeZoneInfo timeZone)
    {
        var cycles = new List<WorkProgrammeCycle>();
        var truncated = false;

        for (var index = 0; ; index++)
        {
            if (!TryComputeDueDate(schedule, index, out var date))
            {
                break;
            }

            if (schedule.EndDate is { } endDate && date > endDate)
            {
                break;
            }

            var dueAtUtc = ResolveDueAtUtc(date, schedule.DueTimeOfDay, timeZone);
            if (dueAtUtc > window.EndUtc)
            {
                break;
            }

            if (dueAtUtc < window.StartUtc)
            {
                continue;
            }

            if (cycles.Count >= window.MaxCycles)
            {
                truncated = true;
                break;
            }

            cycles.Add(new WorkProgrammeCycle
            {
                CycleIndex = index,
                ScheduledDate = date,
                DueAtUtc = dueAtUtc,
                CycleKey = WorkProgrammeCycleKey.ForDueDate(date),
            });
        }

        return new WorkProgrammeCycleWindow { Cycles = cycles, Truncated = truncated };
    }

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

    private static bool TryComputeDueDate(WorkProgrammeSchedule schedule, int cycleIndex, out DateOnly date)
    {
        try
        {
            date = ComputeDueDate(schedule, cycleIndex);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            date = default;
            return false;
        }
    }

    private static DateTime AdvancePastDstGap(DateTime local, TimeZoneInfo timeZone)
    {
        for (var minute = 1; minute <= DstGapSearchMinutes; minute++)
        {
            var candidate = local.AddMinutes(minute);
            if (!timeZone.IsInvalidTime(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"Unable to resolve DST gap for '{local:O}' in time zone '{timeZone.Id}'.");
    }
}
