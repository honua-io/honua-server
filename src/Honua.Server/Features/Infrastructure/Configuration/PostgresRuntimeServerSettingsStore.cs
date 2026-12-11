// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;

namespace Honua.Server.Features.Infrastructure.Configuration;

// The settings live in one data-protected configuration document, so the basemap token is encrypted at rest
// like every other configuration secret. Each read compares the generation this task polled and reads the
// document again only after it moves or after a write committed through this task.
internal sealed class PostgresRuntimeServerSettingsStore(
    PostgresConfigurationDocuments documents, ConfigurationRuntimeRefresh observedGeneration) : IRuntimeServerSettingsStore
{
    private const string DocumentKey = "default";

    private static readonly ConfigurationCollection<RuntimeServerSettings> Collection =
        new("runtime-server-settings", SharedConfigurationJsonContext.Default.RuntimeServerSettings);

    private readonly ConfigurationCollectionStore<RuntimeServerSettings> _store = new(documents, Collection);
    private Cached? _current;

    public RuntimeServerSettings? Current => Volatile.Read(ref _current)?.Settings;

    public async Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default)
    {
        var current = Volatile.Read(ref _current);
        long generation;
        long localWrites;
        try
        {
            generation = await observedGeneration.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
            localWrites = documents.CommittedWrites;
        }
        catch (DbException)
        {
            return current is null ? RuntimeServerSettings.Unreadable : current.Settings;
        }

        if (current is not null && current.Generation == generation && current.LocalWrites == localWrites)
        {
            return current.Settings;
        }

        RuntimeServerSettings? settings;
        try
        {
            var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            settings = snapshot.Documents.FirstOrDefault(document => document.Key == DocumentKey)?.Value;
        }
        catch (DbException)
        {
            return current is null ? RuntimeServerSettings.Unreadable : current.Settings;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            settings = RuntimeServerSettings.Unreadable;
        }

        Volatile.Write(ref _current, new Cached(generation, localWrites, settings));
        return settings;
    }

    public async Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        try
        {
            return (await _store.MutateAsync(DocumentKey, change, cancellationToken).ConfigureAwait(false))!;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            await documents.DeleteKeyAsync([Collection.Kind], DocumentKey, cancellationToken).ConfigureAwait(false);
            return (await _store.MutateAsync(DocumentKey, _ => change(null), cancellationToken).ConfigureAwait(false))!;
        }
    }

    private sealed record Cached(long Generation, long LocalWrites, RuntimeServerSettings? Settings);
}
