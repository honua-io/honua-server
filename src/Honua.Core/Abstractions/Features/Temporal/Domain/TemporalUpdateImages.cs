// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Core.Features.Temporal.Domain;

// A feature's row image before the first change in a diff window and after the last one. The change log does not
// retain images for every change (branch edits, rows logged before image capture); then the images and
// GeometryChanged are null.
public sealed record TemporalUpdateImages
{
    public required long ObjectId { get; init; }

    public JsonElement? AttributesBefore { get; init; }

    public JsonElement? AttributesAfter { get; init; }

    public bool? GeometryChanged { get; init; }

    public bool IsCaptured => AttributesBefore is not null && AttributesAfter is not null && GeometryChanged is not null;
}

public sealed record TemporalUpdateImageQuery
{
    public required int StorageLayerId { get; init; }

    public required long FromGeneration { get; init; }

    public required long ToGeneration { get; init; }

    public required IReadOnlyCollection<long> ObjectIds { get; init; }
}
