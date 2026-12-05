// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;

namespace Honua.Server.Features.Infrastructure.Configuration;

// CORS is evaluated before a request captures its generation, so reads use the generation this task polled.
internal sealed class PostgresRuntimeCorsSettingsStore(
    PostgresConfigurationDocuments documents, ConfigurationRuntimeRefresh observedGeneration) : IRuntimeCorsSettingsStore
{
    private const string DocumentKey = "default";

    private readonly ConfigurationCollectionStore<RuntimeCorsSettings> _store = new(documents,
        new("runtime-cors", SharedConfigurationJsonContext.Default.RuntimeCorsSettings), observedGeneration: observedGeneration);

    public async Task<RuntimeCorsSettings?> GetAsync(CancellationToken cancellationToken = default)
        => (await _store.ReadCurrentByKeyAsync(cancellationToken).ConfigureAwait(false)).GetValueOrDefault(DocumentKey);

    public async Task SaveAsync(RuntimeCorsSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _store.MutateAsync(DocumentKey, _ => settings, cancellationToken).ConfigureAwait(false);
    }
}
