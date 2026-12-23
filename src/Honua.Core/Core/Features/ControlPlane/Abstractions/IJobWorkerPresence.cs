// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.ControlPlane.Abstractions;

// Which runtime profiles a worker polling the shared local queue has announced. A worker outside the
// server process shares only the system database with it, so this is how the server learns it exists.
public interface IJobWorkerPresence
{
    Task AnnounceAsync(IReadOnlyCollection<string> runtimeProfiles, CancellationToken cancellationToken);

    Task<bool> HasRecentWorkerAsync(string runtimeProfile, CancellationToken cancellationToken);

    // Local jobs queued for longer than the presence window whose runtime profile no worker has announced in it.
    // Profiles served by configuration are left out, so their jobs do not fill the bounded result.
    Task<IReadOnlyList<string>> ListUnservedQueuedJobIdsAsync(
        IReadOnlyCollection<string> configuredProfiles, CancellationToken cancellationToken);
}
