// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;

namespace Honua.Server.Features.Admin.Services;

internal sealed class InMemoryRuntimeCorsSettingsStore : IRuntimeCorsSettingsStore
{
    private RuntimeCorsSettings? _settings;

    public Task<RuntimeCorsSettings?> GetAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Volatile.Read(ref _settings));

    public Task SaveAsync(RuntimeCorsSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Volatile.Write(ref _settings, settings);
        return Task.CompletedTask;
    }
}
