// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Admin.Abstractions;

/// <summary>
/// Server settings a platform administrator changes at runtime; every server task reads the same document.
/// A value left unset keeps the configured behaviour.
/// </summary>
public sealed record RuntimeServerSettings
{
    /// <summary>The settings in force when the stored document cannot be read: the public catalog closes.</summary>
    public static RuntimeServerSettings Unreadable { get; } = new() { PublicCatalogEnabled = false, IsUnreadable = true };

    /// <summary>Whether anonymous visitors can read the public catalog of open-data Datasets.</summary>
    public bool PublicCatalogEnabled { get; init; } = true;

    /// <summary>The maximum record count a query returns, or null for the configured maximum.</summary>
    public int? DefaultMaxRecordCount { get; init; }

    /// <summary>The default basemap URL template for Maps, or null for none.</summary>
    public string? DefaultBasemapUrl { get; init; }

    /// <summary>The basemap provider token, kept only inside the encrypted settings document.</summary>
    public string? BasemapToken { get; init; }

    /// <summary>When the settings were last saved.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Who last saved the settings.</summary>
    public string? UpdatedBy { get; init; }

    /// <summary>True when the stored document could not be decrypted or parsed; never stored.</summary>
    [JsonIgnore]
    public bool IsUnreadable { get; init; }
}

/// <summary>Reads and changes the runtime server settings.</summary>
public interface IRuntimeServerSettingsStore
{
    /// <summary>The settings this task read last, for synchronous readers such as query limits.</summary>
    RuntimeServerSettings? Current { get; }

    /// <summary>Reads the settings in force, or null when none were saved.</summary>
    Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies the change to the stored settings atomically, retrying against a concurrent write. An unreadable
    /// document is replaced: the change then receives null.
    /// </summary>
    Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default);
}
