// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Coordination;

namespace Honua.Core.Features.FileImport.Services;

// The in-process runner holds one shared lease per job it runs. A job whose lease another server
// can take was left behind by a server that stopped; a job whose lease is held belongs to a live one.
// Each claim carries its own owner token, so a lease that lapsed and was taken and released by a peer
// is never mistaken for the original claim: a lapsed claim is lost for good and is never re-acquired.
internal sealed class InProcessImportJobLeases(ILeaseStore store)
{
    private const string KeyPrefix = "import-job:";

    private readonly ConcurrentDictionary<string, LeaseClaim> _held = new(StringComparer.Ordinal);

    public string OwnerId { get; } = Guid.NewGuid().ToString("N");

    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RenewInterval => Duration / 3;

    public async Task<bool> TryClaimAsync(string jobId, CancellationToken cancellationToken)
    {
        var claim = new LeaseClaim(KeyPrefix + jobId, $"{OwnerId}:{Guid.NewGuid():N}");
        if (!await store.TryAcquireAsync(claim, Duration, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _held[jobId] = claim;
        return true;
    }

    public LeaseClaim? ClaimFor(string jobId) => _held.TryGetValue(jobId, out var claim) ? claim : null;

    // Extends the job's claim; a claim that has lapsed is dropped and reported lost.
    public async Task<bool> ConfirmAsync(string jobId, CancellationToken cancellationToken)
    {
        if (!_held.TryGetValue(jobId, out var claim))
        {
            return false;
        }

        if (await store.RenewAsync(claim, Duration, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        _held.TryRemove(new KeyValuePair<string, LeaseClaim>(jobId, claim));
        return false;
    }

    // Returns the jobs whose claim lapsed.
    public async Task<IReadOnlyList<string>> RenewAsync(CancellationToken cancellationToken)
    {
        var lost = new List<string>();
        foreach (var jobId in _held.Keys)
        {
            if (!await ConfirmAsync(jobId, cancellationToken).ConfigureAwait(false))
            {
                lost.Add(jobId);
            }
        }

        return lost;
    }

    public async Task ReleaseAsync(string jobId)
    {
        if (_held.TryRemove(jobId, out var claim))
        {
            await store.ReleaseAsync(claim, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
