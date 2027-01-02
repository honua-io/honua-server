// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Attachments.Domain;

public readonly record struct AttachmentKeywordChange
{
    private AttachmentKeywordChange(bool shouldUpdate, string? value)
    {
        ShouldUpdate = shouldUpdate;
        Value = value;
    }

    public bool ShouldUpdate { get; }

    public string? Value { get; }

    public static AttachmentKeywordChange Preserve => default;

    public static AttachmentKeywordChange Set(string? keywords)
        => new(true, string.IsNullOrEmpty(keywords) ? null : keywords);
}
