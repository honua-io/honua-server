// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Migration;

internal static class MigrationTimeoutValidation
{
    internal const int MaxTimeoutSeconds = 4_294_967;

    internal static string? Validate(int? timeoutSeconds, string fieldName)
    {
        if (timeoutSeconds is null)
        {
            return null;
        }

        if (timeoutSeconds.Value <= 0)
        {
            return $"{fieldName} must be greater than 0.";
        }

        if (timeoutSeconds.Value > MaxTimeoutSeconds)
        {
            return $"{fieldName} must be at most {MaxTimeoutSeconds}.";
        }

        return null;
    }
}
