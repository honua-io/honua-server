// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Assets;

namespace Honua.Server.Features.Tasks;

internal static class WorkTaskNotes
{
    private const int MaxLength = 4000;

    public static AssetFieldError? Validate(string? notes)
        => notes is { Length: > MaxLength } || notes?.Contains('\0', StringComparison.Ordinal) == true
            ? new AssetFieldError("notes", $"notes are at most {MaxLength} characters and cannot contain NUL characters.")
            : null;
}
