// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ControlPlane;

internal static class JobWorkerPresenceTiming
{
    public static readonly TimeSpan AnnounceInterval = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan AnnounceRetryInterval = TimeSpan.FromSeconds(5);

    // Long enough for a worker to be restarted, moved or upgraded without its operations being refused.
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    // A job heartbeat this long after the last announcement came from a worker that does not announce itself.
    public static readonly TimeSpan LongestAnnounceGap = TimeSpan.FromMinutes(3);

    // A worker from a release that does not announce itself is known only by the jobs it ran. This long
    // after the last one it no longer counts, so such a worker has a day to be updated with the server.
    public static readonly TimeSpan UnannouncedWorkerWindow = TimeSpan.FromHours(24);
}
