// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// A finding read from one platform event, with the facts that tie it to the other events of the same incident.
internal sealed record OpsPlatformReport(OpsFinding Finding)
{
    public string Reason { get; init; } = "";

    public string? DeploymentId { get; init; }

    public string? TaskDefinition { get; init; }

    public string? ServingMetric { get; init; }

    public string Rule => Finding.Rule;

    public DateTimeOffset At => Finding.DetectedAt;
}
