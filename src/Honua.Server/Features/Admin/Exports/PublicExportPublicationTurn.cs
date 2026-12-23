// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Server.Features.Admin.Exports;

// A promotion and a revocation of the same public Export take turns within this server process, so a
// revocation step never deletes a copy that a promotion made after the step read its record. Servers
// running side by side still rely on each step re-reading the stored record first.
internal static class PublicExportPublicationTurn
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Turns = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim CatalogTurn = new(1, 1);

    // Always acquired after any per-publication turn so lock order is fixed across promotions and revocations.
    public static async Task<IDisposable> EnterCatalogAsync(CancellationToken cancellationToken)
    {
        await CatalogTurn.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Held(CatalogTurn);
    }

    public static async Task<IDisposable> EnterAsync(string publicationId, CancellationToken cancellationToken)
    {
        var turn = Turns.GetOrAdd(publicationId, static _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Held(turn);
    }

    private sealed class Held(SemaphoreSlim turn) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                turn.Release();
            }
        }
    }
}
