// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;

namespace Honua.Server.Features.Admin.Services;

internal sealed class InMemoryRuntimeServerSettingsStore : IRuntimeServerSettingsStore
{
    private readonly Lock _gate = new();
    private RuntimeServerSettings? _settings;

    public RuntimeServerSettings? Current => Volatile.Read(ref _settings);

    public Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Current);

    public Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var settings = change(_settings);
            Volatile.Write(ref _settings, settings);
            return Task.FromResult(settings);
        }
    }
}
