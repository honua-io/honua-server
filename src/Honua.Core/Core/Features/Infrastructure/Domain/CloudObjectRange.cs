// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Domain;

// A byte range of one stored object. With an ExpectedETag the read fails as CloudFileRevisionChangedException
// when the object has changed since that revision.
public sealed record CloudObjectRange
{
    public required string Bucket { get; init; }

    public required string Key { get; init; }

    public required long Offset { get; init; }

    public required int Length { get; init; }

    public string? ExpectedETag { get; init; }
}
