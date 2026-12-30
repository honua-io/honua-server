// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Admin.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Features.Infrastructure.Configuration;

// The settings live in one data-protected configuration document, so the basemap token is encrypted at rest
// like every other configuration secret. Each read compares the generation this task polled and reads the
// document again only after it moves or after a write committed through this task.
internal sealed partial class PostgresRuntimeServerSettingsStore(
    PostgresConfigurationDocuments documents,
    ConfigurationRuntimeRefresh observedGeneration,
    ILogger<PostgresRuntimeServerSettingsStore>? logger = null) : IRuntimeServerSettingsStore
{
    private const string DocumentKey = "default";

    private static readonly ConfigurationCollection<RuntimeServerSettings> Collection =
        new("runtime-server-settings", SharedConfigurationJsonContext.Default.RuntimeServerSettings);

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;
    private readonly ConfigurationCollectionStore<RuntimeServerSettings> _store = new(documents, Collection);
    private Cached? _current;

    public RuntimeServerSettings? Current => Volatile.Read(ref _current)?.Settings;

    public async Task<RuntimeServerSettings?> GetAsync(CancellationToken cancellationToken = default)
    {
        var current = Volatile.Read(ref _current);
        long generation;
        long localWrites;
        try
        {
            generation = await observedGeneration.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
            localWrites = documents.CommittedWrites;
        }
        catch (DbException exception)
        {
            GenerationReadFailed(_logger, current is not null, exception);
            return current is null ? RuntimeServerSettings.Unreadable : current.Settings;
        }

        if (current is not null && current.Generation == generation && current.LocalWrites == localWrites)
        {
            return current.Settings;
        }

        var settings = await ReadSettingsAsync(current, cancellationToken).ConfigureAwait(false);
        if (settings is ReadOutcome.UseFallback fallback)
        {
            return fallback.Settings;
        }

        var loaded = ((ReadOutcome.Loaded)settings).Settings;
        Volatile.Write(ref _current, new Cached(generation, localWrites, loaded));
        return loaded;
    }

    private async Task<ReadOutcome> ReadSettingsAsync(Cached? current, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            return new ReadOutcome.Loaded(snapshot.Documents.FirstOrDefault(document => document.Key == DocumentKey)?.Value);
        }
        catch (DbException exception)
        {
            SettingsReadFailed(_logger, current is not null, exception);
            return new ReadOutcome.UseFallback(current is null ? RuntimeServerSettings.Unreadable : current.Settings);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            SettingsUnreadable(_logger, exception);
            return new ReadOutcome.Loaded(RuntimeServerSettings.Unreadable);
        }
    }

    private abstract record ReadOutcome
    {
        public sealed record Loaded(RuntimeServerSettings? Settings) : ReadOutcome;

        public sealed record UseFallback(RuntimeServerSettings? Settings) : ReadOutcome;
    }

    public async Task<RuntimeServerSettings> UpdateAsync(
        Func<RuntimeServerSettings?, RuntimeServerSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        try
        {
            return (await _store.MutateAsync(DocumentKey, change, cancellationToken).ConfigureAwait(false))!;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            SettingsResetOnUpdate(_logger, exception);
            await documents.DeleteKeyAsync([Collection.Kind], DocumentKey, cancellationToken).ConfigureAwait(false);
            return (await _store.MutateAsync(DocumentKey, _ => change(RuntimeServerSettings.Unreadable), cancellationToken).ConfigureAwait(false))!;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Runtime server settings generation could not be read (usingCached={UsingCached}).")]
    private static partial void GenerationReadFailed(ILogger logger, bool usingCached, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Runtime server settings document could not be read from database (usingCached={UsingCached}).")]
    private static partial void SettingsReadFailed(ILogger logger, bool usingCached, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Saved runtime server settings could not be decrypted or parsed; closing public catalog until overwritten.")]
    private static partial void SettingsUnreadable(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Existing runtime server settings could not be decrypted or parsed during update; replacing document with new value.")]
    private static partial void SettingsResetOnUpdate(ILogger logger, Exception exception);

    private sealed record Cached(long Generation, long LocalWrites, RuntimeServerSettings? Settings);
}
