// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;

namespace Honua.Core.Features.Assets;

public static class WorkProgrammeUnit
{
    public const string Days = "days";
    public const string Weeks = "weeks";
    public const string Months = "months";

    public static IReadOnlyList<string> All { get; } = [Days, Weeks, Months];

    public static bool IsValid(string? unit) => unit is not null && All.Contains(unit, StringComparer.Ordinal);
}

public static class WorkProgrammeMode
{
    public const string DueDate = "due_date";
    public const string Completion = "completion";

    public static IReadOnlyList<string> All { get; } = [DueDate, Completion];

    public static bool IsValid(string? mode) => mode is not null && All.Contains(mode, StringComparer.Ordinal);
}

public static class WorkProgrammeCatchUpPolicy
{
    public const string Preview = "preview";
    public const string SingleBacklog = "single_backlog";
    public const string AllMissed = "all_missed";

    public static IReadOnlyList<string> All { get; } = [Preview, SingleBacklog, AllMissed];

    public static bool IsValid(string? policy) => policy is not null && All.Contains(policy, StringComparer.Ordinal);
}

// Deterministic cycle keys independent of execution attempt, task ID, and display name.
public static class WorkProgrammeCycleKey
{
    public static string ForDueDate(DateOnly scheduledDate)
        => string.Create(CultureInfo.InvariantCulture, $"due:{scheduledDate:yyyy-MM-dd}");

    public static string ForCompletion(int cycleIndex, DateOnly scheduledDate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cycleIndex);
        return string.Create(CultureInfo.InvariantCulture, $"cmp:{cycleIndex}:{scheduledDate:yyyy-MM-dd}");
    }
}

public sealed record WorkProgrammeSchedule
{
    [JsonPropertyName("interval")]
    public required int Interval { get; init; }

    [JsonPropertyName("unit")]
    public required string Unit { get; init; }

    [JsonPropertyName("mode")]
    public required string Mode { get; init; }

    [JsonPropertyName("catchUpPolicy")]
    public required string CatchUpPolicy { get; init; }

    [JsonPropertyName("anchorDate")]
    public required DateOnly AnchorDate { get; init; }

    [JsonPropertyName("dueTimeOfDay")]
    public required TimeOnly DueTimeOfDay { get; init; }

    [JsonPropertyName("timeZoneId")]
    public required string TimeZoneId { get; init; }

    [JsonPropertyName("endDate")]
    public DateOnly? EndDate { get; init; }
}

public sealed record WorkProgramme
{
    [JsonPropertyName("programmeId")]
    public required Guid ProgrammeId { get; init; }

    [JsonPropertyName("serviceId")]
    public required string ServiceId { get; init; }

    [JsonPropertyName("version")]
    public required long Version { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("profileId")]
    public required Guid ProfileId { get; init; }

    [JsonPropertyName("filter")]
    public string? Filter { get; init; }

    [JsonPropertyName("taskType")]
    public required string TaskType { get; init; }

    [JsonPropertyName("schedule")]
    public required WorkProgrammeSchedule Schedule { get; init; }

    [JsonPropertyName("defaultAssignee")]
    public string? DefaultAssignee { get; init; }

    [JsonPropertyName("formIdOverride")]
    public string? FormIdOverride { get; init; }

    [JsonPropertyName("enabled")]
    public required bool Enabled { get; init; }

    [JsonPropertyName("createdBy")]
    public required string CreatedBy { get; init; }

    [JsonPropertyName("createdAt")]
    public required DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("updatedBy")]
    public required string UpdatedBy { get; init; }

    [JsonPropertyName("updatedAt")]
    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record WorkProgrammeCycle
{
    [JsonPropertyName("cycleIndex")]
    public required int CycleIndex { get; init; }

    [JsonPropertyName("scheduledDate")]
    public required DateOnly ScheduledDate { get; init; }

    [JsonPropertyName("dueAtUtc")]
    public required DateTimeOffset DueAtUtc { get; init; }

    [JsonPropertyName("cycleKey")]
    public required string CycleKey { get; init; }
}

public sealed record WorkProgrammeAssetCycleKey
{
    [JsonPropertyName("programmeId")]
    public required Guid ProgrammeId { get; init; }

    [JsonPropertyName("assetId")]
    public required string AssetId { get; init; }

    [JsonPropertyName("cycleKey")]
    public required string CycleKey { get; init; }

    [JsonPropertyName("scheduledDueAt")]
    public required DateTimeOffset ScheduledDueAt { get; init; }

    [JsonPropertyName("programmeRevision")]
    public required long ProgrammeRevision { get; init; }

    [JsonPropertyName("taskId")]
    public Guid? TaskId { get; init; }
}

public sealed record WorkProgrammeWindow(DateTimeOffset StartUtc, DateTimeOffset EndUtc, int MaxCycles);

public sealed record WorkProgrammeCycleWindow
{
    public required IReadOnlyList<WorkProgrammeCycle> Cycles { get; init; }

    public required bool Truncated { get; init; }
}

public sealed record WorkProgrammePreviewRequest
{
    [JsonPropertyName("schedule")]
    public required WorkProgrammeSchedule Schedule { get; init; }

    [JsonPropertyName("startUtc")]
    public required DateTimeOffset StartUtc { get; init; }

    [JsonPropertyName("endUtc")]
    public required DateTimeOffset EndUtc { get; init; }

    [JsonPropertyName("maxCycles")]
    public int MaxCycles { get; init; } = 50;

    [JsonPropertyName("programmeId")]
    public Guid? ProgrammeId { get; init; }

    [JsonPropertyName("expectedVersion")]
    public long ExpectedVersion { get; init; }
}

public sealed record WorkProgrammePreview
{
    [JsonPropertyName("programmeId")]
    public required Guid ProgrammeId { get; init; }

    [JsonPropertyName("expectedVersion")]
    public required long ExpectedVersion { get; init; }

    [JsonPropertyName("asOfUtc")]
    public required DateTimeOffset AsOfUtc { get; init; }

    [JsonPropertyName("scheduledCycles")]
    public required IReadOnlyList<WorkProgrammeCycle> ScheduledCycles { get; init; }

    [JsonPropertyName("missedCycleCount")]
    public required int MissedCycleCount { get; init; }

    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }

    [JsonPropertyName("warnings")]
    public required IReadOnlyList<string> Warnings { get; init; }
}
