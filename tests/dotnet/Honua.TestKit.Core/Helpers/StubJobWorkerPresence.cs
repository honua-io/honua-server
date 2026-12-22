// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.TestKit.Helpers;

// Live workers for exactly the given runtime profiles.
public sealed class StubJobWorkerPresence(params string[] liveProfiles) : IJobWorkerPresence
{
    private readonly HashSet<string> _liveProfiles = new(liveProfiles, StringComparer.Ordinal);

    public void StopAll() => _liveProfiles.Clear();

    public Task AnnounceAsync(IReadOnlyCollection<string> runtimeProfiles, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> HasRecentWorkerAsync(string runtimeProfile, CancellationToken cancellationToken)
        => Task.FromResult(_liveProfiles.Contains(runtimeProfile));

    public Task<IReadOnlyList<string>> ListUnservedQueuedJobIdsAsync(
        IReadOnlyCollection<string> configuredProfiles, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
}
