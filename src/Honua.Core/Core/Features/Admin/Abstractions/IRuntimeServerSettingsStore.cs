// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Admin.Abstractions;

public sealed record RuntimeServerSettings
{
    public static RuntimeServerSettings Unreadable { get; } = new() { PublicCatalogEnabled = false, IsUnreadable = true };

    public bool PublicCatalogEnabled { get; init; } = true;

    public int? DefaultMaxRecordCount { get; init; }

    public string? DefaultBasemapUrl { get; init; }

    public string? BasemapToken { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? UpdatedBy { get; init; }

    [JsonIgnore]
    public bool IsUnreadable { get; init; }
}

public interface IRuntimeServerSettingsStore
{
    RuntimeServerSettings? Current { get; }

    Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default);

    Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default);
}
