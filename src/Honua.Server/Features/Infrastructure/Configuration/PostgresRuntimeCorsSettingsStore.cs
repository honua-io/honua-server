// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;

namespace Honua.Server.Features.Infrastructure.Configuration;

// CORS runs before a request captures its generation, so every preflight compares the generation this task
// polled and reads the document again only after it moves or after a write committed through this task.
internal sealed class PostgresRuntimeCorsSettingsStore(
    PostgresConfigurationDocuments documents, ConfigurationRuntimeRefresh observedGeneration) : IRuntimeCorsSettingsStore
{
    private const string DocumentKey = "default";

    private static readonly ConfigurationCollection<RuntimeCorsSettings> Collection =
        new("runtime-cors", SharedConfigurationJsonContext.Default.RuntimeCorsSettings);

    private readonly ConfigurationCollectionStore<RuntimeCorsSettings> _store = new(documents, Collection);
    private Cached? _current;

    public async Task<RuntimeCorsSettings?> GetAsync(CancellationToken cancellationToken = default)
    {
        var generation = await observedGeneration.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        var localWrites = documents.CommittedWrites;
        var current = Volatile.Read(ref _current);
        if (current is not null && current.Generation == generation && current.LocalWrites == localWrites)
        {
            return current.Settings;
        }

        var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
        var settings = snapshot.Documents.FirstOrDefault(document => document.Key == DocumentKey)?.Value;
        Volatile.Write(ref _current, new Cached(generation, localWrites, settings));
        return settings;
    }

    public async Task SaveAsync(RuntimeCorsSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _store.MutateAsync(DocumentKey, _ => settings, cancellationToken).ConfigureAwait(false);
    }

    private sealed record Cached(long Generation, long LocalWrites, RuntimeCorsSettings? Settings);
}
