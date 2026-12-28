// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Orchestration.Domain;

public sealed class CronExpression
{
    private readonly bool[] _minutes;
    private readonly bool[] _hours;
    private readonly bool[] _daysOfMonth;
    private readonly bool[] _months;
    private readonly bool[] _daysOfWeek;
    private readonly bool _dayOfMonthRestricted;
    private readonly bool _dayOfWeekRestricted;

    private CronExpression(
        bool[] minutes,
        bool[] hours,
        bool[] daysOfMonth,
        bool[] months,
        bool[] daysOfWeek,
        bool dayOfMonthRestricted,
        bool dayOfWeekRestricted,
        string expression)
    {
        _minutes = minutes;
        _hours = hours;
        _daysOfMonth = daysOfMonth;
        _months = months;
        _daysOfWeek = daysOfWeek;
        _dayOfMonthRestricted = dayOfMonthRestricted;
        _dayOfWeekRestricted = dayOfWeekRestricted;
        Expression = expression;
    }

    public string Expression { get; }

    public static CronExpression Parse(string expression)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);

        var fields = expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != 5)
        {
            throw new FormatException($"Cron expression must contain exactly 5 fields but got {fields.Length}: '{expression}'.");
        }

        var minutes = ParseField(fields[0], 0, 59);
        var hours = ParseField(fields[1], 0, 23);
        var daysOfMonth = ParseField(fields[2], 1, 31);
        var months = ParseField(fields[3], 1, 12);
        var daysOfWeek = ParseField(fields[4], 0, 7);
        // Day-of-week 7 is a valid alias for Sunday; fold it back onto 0 to keep evaluation simple.
        if (daysOfWeek.Length == 8 && daysOfWeek[7])
        {
            daysOfWeek[0] = true;
        }

        var compact = new bool[7];
        Array.Copy(daysOfWeek, 0, compact, 0, 7);

        var dayOfMonthRestricted = !IsUnrestrictedField(fields[2]);
        var dayOfWeekRestricted = !IsUnrestrictedField(fields[4]);

        return new CronExpression(
            minutes,
            hours,
            daysOfMonth,
            months,
            compact,
            dayOfMonthRestricted,
            dayOfWeekRestricted,
            expression);
    }

    // A DOM or DOW field is "unrestricted" when it was written as the bare wildcard `*`.
    // POSIX/Vixie cron uses this to decide whether DOM and DOW combine with AND or OR
    // semantics: when both are restricted, either match is enough to fire; otherwise the
    // unrestricted side is ignored.
    private static bool IsUnrestrictedField(string field)
        => field.Trim() == "*";

    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        var afterUtc = after.ToUniversalTime();
        var local = TimeZoneInfo.ConvertTime(afterUtc, timeZone);
        var nextFirstPass = FindNextOccurrenceFrom(local, afterUtc, timeZone);
        var nextRepeated = FindNextRepeatedOccurrence(local, afterUtc, timeZone);

        if (nextRepeated is { } repeated && (nextFirstPass is null || repeated < nextFirstPass.Value))
        {
            return repeated;
        }

        return nextFirstPass;
    }

    private DateTimeOffset? FindNextOccurrenceFrom(DateTimeOffset local, DateTimeOffset afterUtc, TimeZoneInfo timeZone)
    {
        // Advance to the next minute boundary with :00 seconds. Cron granularity is minutes.
        var candidate = new DateTime(
            local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified).AddMinutes(1);

        var limit = candidate.AddDays(1462);
        while (candidate < limit)
        {
            var matched = AdvanceToMatchingMinute(candidate, limit);
            if (matched is null)
            {
                return null;
            }

            candidate = matched.Value;
            var resolved = timeZone.IsInvalidTime(candidate)
                ? FirstValidInstantAfterGap(candidate, timeZone)
                : ResolveAmbiguousOrExact(candidate, timeZone, afterUtc);
            if (resolved is { } instant && instant > afterUtc)
            {
                return instant;
            }

            candidate = candidate.AddMinutes(1);
        }

        return null;
    }

    private DateTime? AdvanceToMatchingMinute(DateTime candidate, DateTime limit)
    {
        while (candidate < limit)
        {
            if (!_months[candidate.Month])
            {
                candidate = new DateTime(candidate.Year, candidate.Month, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
                continue;
            }

            if (!DayMatches(candidate))
            {
                candidate = candidate.Date.AddDays(1);
                continue;
            }

            if (!_hours[candidate.Hour])
            {
                candidate = new DateTime(candidate.Year, candidate.Month, candidate.Day, candidate.Hour, 0, 0, DateTimeKind.Unspecified).AddHours(1);
                continue;
            }

            if (!_minutes[candidate.Minute])
            {
                candidate = candidate.AddMinutes(1);
                continue;
            }

            return candidate;
        }

        return null;
    }

    private DateTimeOffset? FindNextRepeatedOccurrence(DateTimeOffset local, DateTimeOffset afterUtc, TimeZoneInfo timeZone)
    {
        var currentMinute = new DateTime(
            local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified);
        if (!timeZone.IsAmbiguousTime(currentMinute))
        {
            return null;
        }

        var offsets = timeZone.GetAmbiguousTimeOffsets(currentMinute);
        var earliestOffset = offsets.Max();
        var standardOffset = offsets.Min();
        var inSecondPass = local.Offset == standardOffset;
        if (!inSecondPass && !AllowsMultipleHours())
        {
            return null;
        }

        for (var i = 0; i < 60; i++)
        {
            var probe = currentMinute.AddMinutes(i);
            if (!timeZone.IsAmbiguousTime(probe))
            {
                break;
            }

            if (!MatchesDateAndTime(probe))
            {
                continue;
            }

            var instant = new DateTimeOffset(probe, standardOffset).ToUniversalTime();
            if (instant > afterUtc && (inSecondPass || local.Offset == earliestOffset))
            {
                return instant;
            }
        }

        return null;
    }

    private bool AllowsMultipleHours()
    {
        var count = 0;
        for (var i = 0; i < _hours.Length; i++)
        {
            if (_hours[i] && ++count > 1)
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesDateAndTime(DateTime candidate)
        => _months[candidate.Month] && DayMatches(candidate) && _hours[candidate.Hour] && _minutes[candidate.Minute];

    private static DateTimeOffset? ResolveAmbiguousOrExact(DateTime candidate, TimeZoneInfo timeZone, DateTimeOffset afterUtc)
    {
        if (!timeZone.IsAmbiguousTime(candidate))
        {
            var exact = new DateTimeOffset(candidate, timeZone.GetUtcOffset(candidate)).ToUniversalTime();
            return exact > afterUtc ? exact : null;
        }

        // Larger offset means earlier UTC instant (e.g. -04:00 EDT precedes -05:00 EST).
        foreach (var offset in timeZone.GetAmbiguousTimeOffsets(candidate).OrderByDescending(static o => o))
        {
            var instant = new DateTimeOffset(candidate, offset).ToUniversalTime();
            if (instant > afterUtc)
            {
                return instant;
            }
        }

        return null;
    }

    private static DateTimeOffset FirstValidInstantAfterGap(DateTime invalidLocal, TimeZoneInfo timeZone)
    {
        var probe = invalidLocal;
        for (var i = 0; i < 180 && timeZone.IsInvalidTime(probe); i++)
        {
            probe = probe.AddMinutes(1);
        }

        return new DateTimeOffset(probe, timeZone.GetUtcOffset(probe)).ToUniversalTime();
    }

    private bool DayMatches(DateTime candidate)
    {
        var domMatch = _daysOfMonth[candidate.Day];
        var dowMatch = _daysOfWeek[(int)candidate.DayOfWeek];

        // POSIX cron: if both DOM and DOW are restricted (neither is `*`), either match fires.
        // Otherwise fall back to intersection so a bare `*` on one side does not force firings
        // through the restricted side.
        if (_dayOfMonthRestricted && _dayOfWeekRestricted)
        {
            return domMatch || dowMatch;
        }

        return domMatch && dowMatch;
    }

    private static bool[] ParseField(string field, int min, int max)
    {
        var length = max - min + 1 + (max == 7 ? 0 : 0);
        var size = max + 1;
        var result = new bool[size];

        foreach (var part in field.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            ParsePart(part.Trim(), min, max, result);
        }

        if (!result.Skip(min).Take(max - min + 1).Any(x => x))
        {
            throw new FormatException($"Cron field '{field}' did not match any values in the range [{min}, {max}].");
        }

        _ = length;
        return result;
    }

    private static void ParsePart(string part, int min, int max, bool[] result)
    {
        if (string.IsNullOrEmpty(part))
        {
            throw new FormatException("Cron expression contains an empty field part.");
        }

        var step = 1;
        var body = part;
        var slashIndex = part.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex >= 0)
        {
            body = part[..slashIndex];
            var stepText = part[(slashIndex + 1)..];
            if (!int.TryParse(stepText, NumberStyles.Integer, CultureInfo.InvariantCulture, out step) || step <= 0)
            {
                throw new FormatException($"Invalid cron step '{stepText}'.");
            }
        }

        int start;
        int end;

        if (body == "*")
        {
            start = min;
            end = max;
        }
        else if (body.Contains('-', StringComparison.Ordinal))
        {
            var rangeParts = body.Split('-');
            if (rangeParts.Length != 2 ||
                !int.TryParse(rangeParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out start) ||
                !int.TryParse(rangeParts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out end))
            {
                throw new FormatException($"Invalid cron range '{body}'.");
            }
        }
        else
        {
            if (!int.TryParse(body, NumberStyles.Integer, CultureInfo.InvariantCulture, out start))
            {
                throw new FormatException($"Invalid cron value '{body}'.");
            }

            end = slashIndex >= 0 ? max : start;
        }

        if (start < min || end > max || start > end)
        {
            throw new FormatException($"Cron value '{body}' is outside the allowed range [{min}, {max}].");
        }

        for (var value = start; value <= end; value += step)
        {
            result[value] = true;
        }
    }
}
