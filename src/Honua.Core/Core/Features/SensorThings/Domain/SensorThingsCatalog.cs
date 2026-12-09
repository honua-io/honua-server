// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.SensorThings.Domain;

public sealed record SensorThingsObservation
{
    public required long Id { get; init; }

    public required long DatastreamId { get; init; }

    public required DateTimeOffset PhenomenonTime { get; init; }

    public DateTimeOffset? ResultTime { get; init; }

    public required double? Result { get; init; }

    public System.Text.Json.JsonElement? JsonResult { get; init; }

    public DateTimeOffset? PhenomenonTimeEnd { get; init; }

    public long? FeatureOfInterestId { get; init; }
}
