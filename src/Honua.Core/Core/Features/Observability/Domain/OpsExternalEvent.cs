// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Observability.Domain;

public sealed record OpsExternalEvent(string Id, DateTimeOffset OccurredAt, string Body);

// A null detail type covers every detail type of the source.
public sealed record OpsExternalEventKind(string Source, string? DetailType = null)
{
    public static OpsExternalEventKind CloudWatchAlarm { get; } = new("aws.cloudwatch", "CloudWatch Alarm State Change");

    public static OpsExternalEventKind Database { get; } = new("aws.rds");
}

public static class OpsDatabaseKeyEventIds
{
    public const string LosingAccess = "RDS-EVENT-0418";
    public const string Inaccessible = "RDS-EVENT-0419";
    public const string Accessible = "RDS-EVENT-0420";
    public const string DatabaseDeleted = "RDS-EVENT-0003";
}

// Reported once per change, so the latest event about a resource describes it however old the event is.
// No event ids means that every event of the kind reports the condition.
public sealed record OpsLastingCondition(OpsExternalEventKind Kind, IReadOnlyList<string> EventIds)
{
    public static IReadOnlyList<OpsLastingCondition> All { get; } =
    [
        new(OpsExternalEventKind.CloudWatchAlarm, []),
        new(OpsExternalEventKind.Database,
        [
            OpsDatabaseKeyEventIds.LosingAccess,
            OpsDatabaseKeyEventIds.Inaccessible,
            OpsDatabaseKeyEventIds.Accessible,
            OpsDatabaseKeyEventIds.DatabaseDeleted,
        ]),
    ];
}

public sealed record OpsExternalEventQuery
{
    public required DateTimeOffset Since { get; init; }

    public required IReadOnlyList<OpsExternalEventKind> Kinds { get; init; }

    // The last event of the previous page.
    public OpsExternalEvent? After { get; init; }

    public int PageSize { get; init; } = 1000;
}

public sealed record OpsEventQueueMessage(string ReceiptHandle, string Body);
