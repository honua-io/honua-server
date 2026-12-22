// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

internal static class JobWorkerPresenceTiming
{
    public static readonly TimeSpan AnnounceInterval = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan AnnounceRetryInterval = TimeSpan.FromSeconds(5);

    // Long enough for a worker to be restarted, moved or upgraded without its operations being refused.
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
}
