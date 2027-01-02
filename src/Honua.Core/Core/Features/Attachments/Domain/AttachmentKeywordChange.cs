// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Attachments.Domain;

public readonly record struct AttachmentKeywordChange
{
    public bool ShouldUpdate { get; private init; }

    public string? Value { get; private init; }

    public static AttachmentKeywordChange Preserve => default;

    public static AttachmentKeywordChange Set(string? keywords)
        => new() { ShouldUpdate = true, Value = string.IsNullOrEmpty(keywords) ? null : keywords };
}

public sealed record AttachmentReplacementRequest
{
    public required int LayerId { get; init; }
    public required long FeatureId { get; init; }
    public required long AttachmentId { get; init; }
    public required string Filename { get; init; }
    public required string ContentType { get; init; }
    public required Stream Content { get; init; }
    public AttachmentKeywordChange Keywords { get; init; } = AttachmentKeywordChange.Preserve;
}
