// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.LayerUsage;

internal static class LayerUsageShutdown
{
    // Leaves most of the host's shutdown time to the services that stop later.
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    // Cancelling a database command can itself block while the database is unreachable, so the work runs
    // on its own thread and the wait ends on time whatever the work does. True when the work finished.
    public static async Task<bool> TryFinishAsync(Func<Task> work, TimeSpan limit, CancellationToken cancellationToken)
    {
        var running = Task.Run(work, CancellationToken.None);
        if (await Task.WhenAny(running, Task.Delay(limit, cancellationToken)).ConfigureAwait(false) != running)
        {
            return false;
        }

        await running.ConfigureAwait(false);
        return true;
    }
}
