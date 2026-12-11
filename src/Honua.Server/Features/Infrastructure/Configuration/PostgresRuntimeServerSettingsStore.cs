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

    // A document that cannot be decrypted or read closes the public catalog and keeps configured limits.
    private static readonly RuntimeServerSettings Unreadable = new() { PublicCatalogEnabled = false };

    private readonly ConfigurationCollectionStore<RuntimeServerSettings> _store = new(documents, Collection);
    private Cached? _current;

    public RuntimeServerSettings? Current => Volatile.Read(ref _current)?.Settings;

    public async Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default)
    {
        var current = Volatile.Read(ref _current);
        try
        {
            var generation = await observedGeneration.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
            var localWrites = documents.CommittedWrites;
            if (current is not null && current.Generation == generation && current.LocalWrites == localWrites)
            {
                return current.Settings;
            }

            var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            var settings = snapshot.Documents.FirstOrDefault(document => document.Key == DocumentKey)?.Value;
            Volatile.Write(ref _current, new Cached(generation, localWrites, settings));
            return settings;
        }
        catch (DbException)
        {
            return current is null ? Unreadable : current.Settings;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return Unreadable;
        }
    }

    public async Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var settings = await _store.MutateAsync(DocumentKey, change, cancellationToken).ConfigureAwait(false);
        return settings!;
    }

    private sealed record Cached(long Generation, long LocalWrites, RuntimeServerSettings? Settings);
}
