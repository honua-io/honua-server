// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;

namespace Honua.Core.Features.Infrastructure.Coordination;

// Entries leave the dictionary only when their last holder or waiter leaves, so every
// caller for one key waits on the same semaphore and the dictionary holds only keys in use.
// Semaphores never allocate OS wait handles, so in-flight callers may still release theirs
// safely after Clear() or owner disposal.
internal sealed class KeyedAsyncLock
{
    private readonly ConcurrentDictionary<string, KeyLockEntry> _entries = new(StringComparer.Ordinal);

    internal async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        var entry = Retain(key);
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ReleaseReference(key, entry);
            throw;
        }

        return new Lease(this, key, entry);
    }

    internal int Count => _entries.Count;

    internal void Clear() => _entries.Clear();

    private KeyLockEntry Retain(string key)
    {
        while (true)
        {
            var entry = _entries.GetOrAdd(key, static _ => new KeyLockEntry());
            lock (entry)
            {
                if (!entry.Retired)
                {
                    entry.References++;
                    return entry;
                }
            }
        }
    }

    private void ReleaseReference(string key, KeyLockEntry entry)
    {
        lock (entry)
        {
            if (--entry.References > 0)
            {
                return;
            }

            entry.Retired = true;
            _entries.TryRemove(new KeyValuePair<string, KeyLockEntry>(key, entry));
        }
    }

    private sealed class KeyLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }

        public bool Retired { get; set; }
    }

    private sealed class Lease(KeyedAsyncLock owner, string key, KeyLockEntry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            entry.Semaphore.Release();
            owner.ReleaseReference(key, entry);
        }
    }
}
