// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

// Replaces the configured production CORS origins while it exists; every server task reads the same document.
public sealed record RuntimeCorsSettings
{
    public required IReadOnlyList<string> AllowedOrigins { get; init; }

    public required bool AllowCredentials { get; init; }

    public required int PreflightMaxAgeMinutes { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public interface IRuntimeCorsSettingsStore
{
    Task<RuntimeCorsSettings?> GetAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(RuntimeCorsSettings settings, CancellationToken cancellationToken = default);
}
