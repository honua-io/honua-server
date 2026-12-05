// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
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

    // A document that cannot be decrypted or read refuses every origin rather than restoring the configured ones,
    // and a database that cannot be reached keeps the settings last read.
    private static readonly RuntimeCorsSettings RefuseAll = new()
    {
        AllowedOrigins = [],
        AllowCredentials = false,
        PreflightMaxAgeMinutes = 0
    };

    public async Task<RuntimeCorsSettings?> GetAsync(CancellationToken cancellationToken = default)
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

            var settings = ReadSettings(await _store.ReadAsync(cancellationToken).ConfigureAwait(false));
            Volatile.Write(ref _current, new Cached(generation, localWrites, settings));
            return settings;
        }
        catch (DbException)
        {
            return current is null ? RefuseAll : current.Settings;
        }
    }

    private static RuntimeCorsSettings? ReadSettings(ConfigurationSnapshot<RuntimeCorsSettings> snapshot)
        => snapshot.UnreadableKeys.Contains(DocumentKey, StringComparer.Ordinal)
            ? RefuseAll
            : snapshot.Documents.FirstOrDefault(document => document.Key == DocumentKey)?.Value;

    public async Task SaveAsync(RuntimeCorsSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _store.MutateAsync(DocumentKey, _ => settings, cancellationToken).ConfigureAwait(false);
    }

    private sealed record Cached(long Generation, long LocalWrites, RuntimeCorsSettings? Settings);
}
