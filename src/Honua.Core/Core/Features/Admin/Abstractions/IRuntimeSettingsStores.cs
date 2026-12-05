// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

public sealed record RuntimeCorsSettingsRecord
{
    public required IReadOnlyList<string> AllowedOrigins { get; init; }

    public required bool AllowCredentials { get; init; }

    public required int PreflightMaxAgeMinutes { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public sealed record RuntimeCorsSettingsUpdate
{
    public required IReadOnlyList<string> AllowedOrigins { get; init; }

    public required bool AllowCredentials { get; init; }

    public required int PreflightMaxAgeMinutes { get; init; }

    public string? UpdatedBy { get; init; }
}

public interface IRuntimeCorsSettingsStore
{
    RuntimeCorsSettingsRecord? GetCached();

    Task<RuntimeCorsSettingsRecord?> GetAsync(CancellationToken cancellationToken = default);

    Task<RuntimeCorsSettingsRecord> SaveAsync(
        RuntimeCorsSettingsUpdate update,
        CancellationToken cancellationToken = default);
}

public sealed record RuntimeServerSettingsRecord
{
    public required bool PublicCatalogEnabled { get; init; }

    public required int DefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public string? MapboxToken { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public sealed record RuntimeServerSettingsUpdate
{
    public required bool PublicCatalogEnabled { get; init; }

    public required int DefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public string? MapboxToken { get; init; }

    public string? UpdatedBy { get; init; }
}

public interface IRuntimeServerSettingsStore
{
    Task<RuntimeServerSettingsRecord?> GetAsync(CancellationToken cancellationToken = default);

    Task<RuntimeServerSettingsRecord> SaveAsync(
        RuntimeServerSettingsUpdate update,
        CancellationToken cancellationToken = default);
}

public interface IPostgresDatabaseDiscoveryService
{
    Task<IReadOnlyList<string>> ListDatabasesAsync(
        string connectionString,
        CancellationToken cancellationToken = default);
}
