// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Server.Tests.Features.Admin;

// Holds each expected registration until all of them arrive, so concurrent ingests all pass their
// conflict check and finish their upload before any of them registers.
internal sealed class RegistrationRendezvous
{
    private static readonly TimeSpan MostWait = TimeSpan.FromSeconds(30);

    private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _expected;
    private int _arrived;

    public int Arrived => Volatile.Read(ref _arrived);

    public void Expect(int registrations) => _expected = registrations;

    public async Task WaitAsync()
    {
        if (_expected == 0)
        {
            return;
        }

        if (Interlocked.Increment(ref _arrived) >= _expected)
        {
            _allArrived.TrySetResult();
        }

        await _allArrived.Task.WaitAsync(MostWait);
    }
}

internal sealed class RendezvousRegistration(ISceneRegistrationService inner, RegistrationRendezvous rendezvous)
    : ISceneRegistrationService
{
    public async Task<SceneDatasetRecord> RegisterAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default)
    {
        await rendezvous.WaitAsync();
        return await inner.RegisterAsync(record, cancellationToken);
    }

    public Task<SceneDatasetRecord?> GetAsync(Guid datasetId, CancellationToken cancellationToken = default)
        => inner.GetAsync(datasetId, cancellationToken);

    public Task<SceneDatasetRecord?> GetBySceneIdAsync(string id, CancellationToken cancellationToken = default)
        => inner.GetBySceneIdAsync(id, cancellationToken);

    public Task<IReadOnlyList<SceneDatasetRecord>> ListAsync(bool includeInactive = false, CancellationToken cancellationToken = default)
        => inner.ListAsync(includeInactive, cancellationToken);

    public Task<SceneDatasetRecord> UpdateAsync(SceneDatasetRecord record, CancellationToken cancellationToken = default)
        => inner.UpdateAsync(record, cancellationToken);

    public Task<bool> DeactivateAsync(Guid datasetId, CancellationToken cancellationToken = default)
        => inner.DeactivateAsync(datasetId, cancellationToken);
}
