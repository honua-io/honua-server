// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Observability.Domain;

public sealed record OpsExternalEvent(string Id, DateTimeOffset OccurredAt, string Body);

// A null detail type covers every detail type of the source.
public sealed record OpsExternalEventKind(string Source, string? DetailType = null)
{
    // Reported once per change of state, so the latest event of an alarm describes it however old the event is.
    public static OpsExternalEventKind CloudWatchAlarm { get; } = new("aws.cloudwatch", "CloudWatch Alarm State Change");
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
