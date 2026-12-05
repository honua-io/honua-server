// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;

namespace Honua.Server.Features.Admin.Services;

internal sealed class InMemoryRuntimeCorsSettingsStore : IRuntimeCorsSettingsStore
{
    private volatile RuntimeCorsSettingsRecord? _current;

    public RuntimeCorsSettingsRecord? GetCached() => _current;

    public Task<RuntimeCorsSettingsRecord?> GetAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_current);

    public Task<RuntimeCorsSettingsRecord> SaveAsync(
        RuntimeCorsSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var record = new RuntimeCorsSettingsRecord
        {
            AllowedOrigins = update.AllowedOrigins.ToArray(),
            AllowCredentials = update.AllowCredentials,
            PreflightMaxAgeMinutes = update.PreflightMaxAgeMinutes,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = update.UpdatedBy,
        };
        _current = record;
        return Task.FromResult(record);
    }
}

internal sealed class InMemoryRuntimeServerSettingsStore : IRuntimeServerSettingsStore
{
    private volatile RuntimeServerSettingsRecord? _current;

    public Task<RuntimeServerSettingsRecord?> GetAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(_current);

    public Task<RuntimeServerSettingsRecord> SaveAsync(
        RuntimeServerSettingsUpdate update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var record = new RuntimeServerSettingsRecord
        {
            PublicCatalogEnabled = update.PublicCatalogEnabled,
            DefaultMaxRecordCount = update.DefaultMaxRecordCount,
            DefaultBasemapUrl = update.DefaultBasemapUrl,
            MapboxToken = update.MapboxToken,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = update.UpdatedBy,
        };
        _current = record;
        return Task.FromResult(record);
    }
}
