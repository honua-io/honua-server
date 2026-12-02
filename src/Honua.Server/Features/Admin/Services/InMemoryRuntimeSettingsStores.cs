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
        IReadOnlyList<string> allowedOrigins,
        bool allowCredentials,
        int preflightMaxAgeMinutes,
        string? updatedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        var record = new RuntimeCorsSettingsRecord(
            allowedOrigins.ToArray(),
            allowCredentials,
            preflightMaxAgeMinutes,
            DateTimeOffset.UtcNow,
            updatedBy);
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
        bool publicCatalogEnabled,
        int defaultMaxRecordCount,
        string? defaultBasemapUrl,
        string? mapboxToken,
        string? updatedBy,
        CancellationToken cancellationToken = default)
    {
        var record = new RuntimeServerSettingsRecord(
            publicCatalogEnabled,
            defaultMaxRecordCount,
            defaultBasemapUrl,
            mapboxToken,
            DateTimeOffset.UtcNow,
            updatedBy);
        _current = record;
        return Task.FromResult(record);
    }
}
