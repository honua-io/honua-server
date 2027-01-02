// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;

namespace Honua.Server.Features.Infrastructure.Configuration;

// Optimistic writes re-read after conflicts, so independent tasks never overwrite unseen changes.
internal sealed class ConfigurationCollectionStore<T>(
    PostgresConfigurationDocuments documents, ConfigurationCollection<T> collection, IHttpContextAccessor? contexts = null)
    where T : class
{
    private readonly StrongBox<Cached?> _current = new();
    private readonly StrongBox<Cached?> _currentReadable = new();

    public Task<ConfigurationSnapshot<T>> ReadAsync(CancellationToken token) => documents.ReadAsync(collection, token);

    // Hot-path readers reuse the decrypted snapshot while the shared generation is unchanged. The request's
    // generation was captured before authentication; outside a request the generation row is read directly.
    public async Task<ConfigurationSnapshot<T>> ReadCurrentAsync(CancellationToken token)
        => (await ReadCachedAsync(_current, ReadAsync, token).ConfigureAwait(false)).Snapshot;

    // For enforcement on every request: one unreadable document neither hides the others nor is read again until the
    // generation changes.
    public async Task<ConfigurationSnapshot<T>> ReadCurrentReadableAsync(CancellationToken token)
        => (await ReadCachedAsync(_currentReadable, readToken => documents.ReadReadableAsync(collection, readToken), token)
            .ConfigureAwait(false)).Snapshot;

    // The current documents by key, built once for each snapshot.
    public async Task<IReadOnlyDictionary<string, T>> ReadCurrentByKeyAsync(CancellationToken token)
        => (await ReadCachedAsync(_current, ReadAsync, token).ConfigureAwait(false)).ByKey;

    private async Task<Cached> ReadCachedAsync(
        StrongBox<Cached?> cache, Func<CancellationToken, Task<ConfigurationSnapshot<T>>> read, CancellationToken token)
    {
        var generation = contexts?.HttpContext?.Items[RequestConfigurationGeneration.ContextKey] is long captured
            ? captured
            : await documents.GetGenerationAsync(token).ConfigureAwait(false);
        // A write committed through this task's documents since the snapshot was read discards it too, so the writing
        // request reads its own change; the count is taken first, so a read that began before a write is never kept.
        var localWrites = documents.CommittedWrites;
        var current = Volatile.Read(ref cache.Value);
        if (current is not null && current.LocalWrites == localWrites && current.Snapshot.Generation == generation)
        {
            return current;
        }
        current = new(await read(token).ConfigureAwait(false), localWrites);
        Volatile.Write(ref cache.Value, current);
        return current;
    }

    public async Task<T> CreateAsync(string key, T value, CancellationToken token)
    {
        if (!await TryCreateAsync(key, value, token).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Configuration already exists.");
        }
        return value;
    }

    public Task<bool> TryCreateAsync(string key, T value, CancellationToken token)
        => documents.WriteAsync(collection, new(key, 0, value), token);

    public async Task<T?> MutateAsync(string key, Func<T?, T?> mutation, CancellationToken token)
    {
        for (var attempt = 0; attempt < ConfigurationWriteContention.MaxAttempts; attempt++)
        {
            var current = await documents.FindAsync(collection, key, token).ConfigureAwait(false);
            var next = mutation(current is null ? null : current.Value);
            if (ReferenceEquals(next, current?.Value))
            {
                return next;
            }
            if (await documents.WriteAsync(collection, new(key, current?.Revision ?? 0, next), token).ConfigureAwait(false))
            {
                return next;
            }
            await ConfigurationWriteContention.PauseAsync(attempt, token).ConfigureAwait(false);
        }
        throw new ConfigurationWriteConflictException();
    }

    // Replaces the whole value without reading the current one, which may be unreadable.
    public Task ReplaceAsync(string key, T value, CancellationToken token) => WriteOverCurrentAsync(key, value, token);

    public Task<bool> DeleteAsync(string key, CancellationToken token) => WriteOverCurrentAsync(key, null, token);

    // Returns false only when there is no document to delete.
    private async Task<bool> WriteOverCurrentAsync(string key, T? value, CancellationToken token)
    {
        for (var attempt = 0; attempt < ConfigurationWriteContention.MaxAttempts; attempt++)
        {
            var revision = await documents.FindRevisionAsync(new(collection.Kind, key), token).ConfigureAwait(false);
            if (revision is null && value is null) { return false; }
            if (await documents.WriteAsync(collection, new(key, revision ?? 0, value), token).ConfigureAwait(false)) { return true; }
            await ConfigurationWriteContention.PauseAsync(attempt, token).ConfigureAwait(false);
        }
        throw new ConfigurationWriteConflictException();
    }

    // Deletes the document and its dependents only if verify accepts the current value; verify throws to refuse.
    // A concurrent write between the read and the delete is retried, so the value deleted is always the one verified.
    public async Task<bool> DeleteVerifiedAsync(string key, Action<T> verify, CancellationToken token)
    {
        for (var attempt = 0; attempt < ConfigurationWriteContention.MaxAttempts; attempt++)
        {
            var current = await documents.FindAsync(collection, key, token).ConfigureAwait(false);
            if (current is null) { return false; }
            verify(current.Value);
            if (await documents.DeleteWithDependentsAsync(collection, current, token).ConfigureAwait(false)) { return true; }
            await ConfigurationWriteContention.PauseAsync(attempt, token).ConfigureAwait(false);
        }
        throw new ConfigurationWriteConflictException();
    }

    // Deletes the document and, in the same transaction, its dependents. Returns whether this collection had the
    // document; dependents left by an earlier delete are removed either way.
    public async Task<bool> DeleteWithDependentsAsync(string key, CancellationToken token)
    {
        var deleted = await documents.DeleteKeyAsync([collection.Kind, .. collection.DependentKinds], key, token).ConfigureAwait(false);
        return deleted.Contains(collection.Kind, StringComparer.Ordinal);
    }

    private sealed class Cached(ConfigurationSnapshot<T> snapshot, long localWrites)
    {
        private Dictionary<string, T>? _byKey;

        public ConfigurationSnapshot<T> Snapshot => snapshot;

        public long LocalWrites => localWrites;

        public IReadOnlyDictionary<string, T> ByKey => _byKey ??= snapshot.Documents.ToDictionary(
            static document => document.Key, static document => document.Value, StringComparer.Ordinal);
    }
}
