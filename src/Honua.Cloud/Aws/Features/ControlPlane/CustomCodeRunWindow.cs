// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

// Bounds the queue wait and run time that a custom-code job token is issued for, so the
// token never outlives, or expires before, the window AWS Batch is given.
internal static class CustomCodeRunWindow
{
    internal const int DefaultRunSeconds = 3600;
    private const int MaxSeconds = 86400;

    internal static int RequireSeconds(int seconds, string setting)
        => seconds is >= 1 and <= MaxSeconds
            ? seconds
            : throw new InvalidOperationException(
                $"Custom-code {setting} must be between 1 and {MaxSeconds} seconds.");
}
