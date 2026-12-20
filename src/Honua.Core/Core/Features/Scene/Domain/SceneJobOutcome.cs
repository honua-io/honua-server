// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Scene.Domain;

public enum SceneJobOutcome
{
    Published,
    Failed,
    LimitExceeded,
    Cancelled,
}

public static class SceneJobOutcomeExtensions
{
    public static string ToWireValue(this SceneJobOutcome outcome) => outcome switch
    {
        SceneJobOutcome.Published => "published",
        SceneJobOutcome.Failed => "failed",
        SceneJobOutcome.LimitExceeded => "limit_exceeded",
        SceneJobOutcome.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown scene job outcome."),
    };
}
