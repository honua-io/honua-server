// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

// Why one attempt of a job ended. Every reader of the job sees the reason.
internal sealed record AttemptEnd(string Reason, string? Code = null)
{
    public static implicit operator AttemptEnd(string reason) => new(reason);
}
