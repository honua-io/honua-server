// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

// Server settings a platform administrator changes at runtime; every server task reads the same document.
// A value left unset keeps the configured behaviour.
public sealed record RuntimeServerSettings
{
    public bool PublicCatalogEnabled { get; init; } = true;

    public int? DefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    // Kept only inside the encrypted settings document and never returned by the settings API.
    public string? BasemapToken { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }
}

public interface IRuntimeServerSettingsStore
{
    // The settings this task read last, for synchronous readers such as query validation.
    RuntimeServerSettings? Current { get; }

    Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default);

    // Applies the change to the stored settings atomically, retrying against a concurrent write.
    Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default);
}
