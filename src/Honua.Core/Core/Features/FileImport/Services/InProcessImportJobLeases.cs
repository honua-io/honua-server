// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Coordination;

namespace Honua.Core.Features.FileImport.Services;

// The in-process runner holds one shared lease per job it runs. A job whose lease another server
// can take was left behind by a server that stopped; a job whose lease is held belongs to a live one.
internal sealed class InProcessImportJobLeases(ILeaseStore store)
{
    private const string KeyPrefix = "import-job:";

    private readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.Ordinal);

    public string OwnerId { get; } = Guid.NewGuid().ToString("N");

    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RenewInterval => Duration / 3;

    public async Task<bool> TryClaimAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!await store.TryAcquireAsync(Claim(jobId), Duration, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _held[jobId] = 0;
        return true;
    }

    // Returns the jobs whose lease lapsed and was taken by another server.
    public async Task<IReadOnlyList<string>> RenewAsync(CancellationToken cancellationToken)
    {
        var lost = new List<string>();
        foreach (var jobId in _held.Keys)
        {
            if (!await store.RenewAsync(Claim(jobId), Duration, cancellationToken).ConfigureAwait(false)
                && !await store.TryAcquireAsync(Claim(jobId), Duration, cancellationToken).ConfigureAwait(false))
            {
                _held.TryRemove(jobId, out _);
                lost.Add(jobId);
            }
        }

        return lost;
    }

    public async Task ReleaseAsync(string jobId)
    {
        if (_held.TryRemove(jobId, out _))
        {
            await store.ReleaseAsync(Claim(jobId), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private LeaseClaim Claim(string jobId) => new(KeyPrefix + jobId, OwnerId);
}
