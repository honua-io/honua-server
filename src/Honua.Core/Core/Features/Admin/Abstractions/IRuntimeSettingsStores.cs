// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

public sealed record RuntimeCorsSettingsRecord(
    IReadOnlyList<string> AllowedOrigins,
    bool AllowCredentials,
    int PreflightMaxAgeMinutes,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

public interface IRuntimeCorsSettingsStore
{
    RuntimeCorsSettingsRecord? GetCached();

    Task<RuntimeCorsSettingsRecord?> GetAsync(CancellationToken cancellationToken = default);

    Task<RuntimeCorsSettingsRecord> SaveAsync(
        IReadOnlyList<string> allowedOrigins,
        bool allowCredentials,
        int preflightMaxAgeMinutes,
        string? updatedBy,
        CancellationToken cancellationToken = default);
}

public sealed record RuntimeServerSettingsRecord(
    bool PublicCatalogEnabled,
    int DefaultMaxRecordCount,
    string? DefaultBasemapUrl,
    string? MapboxToken,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy);

public interface IRuntimeServerSettingsStore
{
    Task<RuntimeServerSettingsRecord?> GetAsync(CancellationToken cancellationToken = default);

    Task<RuntimeServerSettingsRecord> SaveAsync(
        bool publicCatalogEnabled,
        int defaultMaxRecordCount,
        string? defaultBasemapUrl,
        string? mapboxToken,
        string? updatedBy,
        CancellationToken cancellationToken = default);
}

public interface IPostgresDatabaseDiscoveryService
{
    Task<IReadOnlyList<string>> ListDatabasesAsync(
        string connectionString,
        CancellationToken cancellationToken = default);
}
