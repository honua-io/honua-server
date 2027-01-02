// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Identity.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.Configuration;

// The configuration_generation this task last observed. The background poller refreshes it every poll
// interval, so a read request takes it from memory. A write committed through this task, or an
// observation older than the stale bound, sends the next caller to Postgres first, so a task whose
// poll keeps failing confirms the configuration it serves on every request.
internal sealed partial class ConfigurationRuntimeRefresh(
    PostgresConfigurationDocuments documents,
    OidcRuntimeProviderRegistry registry,
    IOptions<ConfigurationGenerationOptions>? options = null) : IConfigurationGenerationRefresher, IDisposable
{
    // Each trust read logs every unreadable document, so an outage must not repeat it on every poll.
    internal static readonly TimeSpan TrustRetryInterval = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _staleAfter = (options?.Value ?? new ConfigurationGenerationOptions()).EffectiveStaleAfter();
    private long _generation = -1;
    private long _observedLocalWrites = -1;
    private long _observedAt;
    private Func<CancellationToken, Task<bool>>? _refreshClientCertificateTrust;
    private ILogger _trustRefreshLogger = NullLogger.Instance;
    private TimeProvider _trustRetryClock = TimeProvider.System;
    private long _trustRefreshFailedAt;
    private int _trustRefreshPending;
    private int _trustRefreshFailing;

    internal void RegisterClientCertificateTrustRefresh(
        Func<CancellationToken, Task<bool>> refreshTrust,
        ILogger? logger = null,
        TimeProvider? retryClock = null)
    {
        Volatile.Write(ref _trustRetryClock, retryClock ?? TimeProvider.System);
        Volatile.Write(ref _trustRefreshLogger, logger ?? NullLogger.Instance);
        Volatile.Write(ref _refreshClientCertificateTrust, refreshTrust);
    }

    public long? ObservedGeneration
    {
        get
        {
            var current = Interlocked.Read(ref _generation);
            return current >= 0 ? current : null;
        }
    }

    public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken)
        => TrustedObservation() is { } generation ? Task.FromResult(generation) : RefreshAsync(cancellationToken);

    public async Task<long> RefreshAsync(CancellationToken cancellationToken)
    {
        var localWrites = documents.CommittedWrites;
        var generation = await documents.GetGenerationAsync(cancellationToken).ConfigureAwait(false);
        if (generation == Interlocked.Read(ref _generation) && !IsTrustRetryDue())
        {
            MarkObserved(localWrites);
            return generation;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RefreshUnderGateAsync(generation, localWrites, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    async Task IConfigurationGenerationRefresher.RefreshAsync(CancellationToken cancellationToken)
        => _ = await RefreshAsync(cancellationToken).ConfigureAwait(false);

    private long? TrustedObservation()
    {
        var generation = Interlocked.Read(ref _generation);
        var trusted = generation >= 0
            && documents.CommittedWrites == Interlocked.Read(ref _observedLocalWrites)
            && TimeProvider.System.GetElapsedTime(Interlocked.Read(ref _observedAt)) <= _staleAfter;
        return trusted ? generation : null;
    }

    private bool IsTrustRetryDue()
        => Volatile.Read(ref _trustRefreshPending) != 0
            && Volatile.Read(ref _trustRetryClock).GetElapsedTime(Interlocked.Read(ref _trustRefreshFailedAt)) >= TrustRetryInterval;

    private async Task<long> RefreshUnderGateAsync(long generation, long localWrites, CancellationToken cancellationToken)
    {
        if (generation != Interlocked.Read(ref _generation))
        {
            return await ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (IsTrustRetryDue())
        {
            await TryRefreshClientCertificateTrustAsync(cancellationToken).ConfigureAwait(false);
        }

        MarkObserved(localWrites);
        return generation;
    }

    private async Task<long> ReloadAsync(CancellationToken cancellationToken)
    {
        var localWrites = documents.CommittedWrites;
        // Every request waits for this reload, so one unreadable provider must not refuse them all.
        var snapshot = await documents.ReadReadableAsync(new ConfigurationCollection<OidcProviderConfiguration>(
            "oidc-provider", SharedConfigurationJsonContext.Default.OidcProviderConfiguration), cancellationToken).ConfigureAwait(false);
        registry.Replace(snapshot.Documents.Select(document => new OidcRuntimeProvider(
            document.Value.ProviderId.ToString("D"), document.Value.ProviderType, document.Value.Name,
            document.Value.Authority, document.Value.ClientId, document.Value.Enabled, document.Value.ClientSecret))
            .Concat(snapshot.UnreadableKeys.Select(OidcRuntimeProvider.Unreadable)).ToArray());
        await TryRefreshClientCertificateTrustAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Exchange(ref _generation, snapshot.Generation);
        MarkObserved(localWrites);
        return snapshot.Generation;
    }

    private async Task TryRefreshClientCertificateTrustAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _refreshClientCertificateTrust) is not { } refreshTrust)
        {
            Volatile.Write(ref _trustRefreshPending, 0);
            return;
        }

        try
        {
            if (await refreshTrust(cancellationToken).ConfigureAwait(false))
            {
                RecordTrustRefreshSuccess();
                return;
            }

            RecordTrustRefreshIncomplete();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException
            && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            RecordTrustRefreshFailure(exception);
        }
    }

    private void RecordTrustRefreshSuccess()
    {
        Volatile.Write(ref _trustRefreshPending, 0);
        if (Interlocked.Exchange(ref _trustRefreshFailing, 0) != 0)
        {
            var logger = Volatile.Read(ref _trustRefreshLogger);
            LogTrustSnapshotRefreshRecovered(logger);
        }
    }

    private void RecordTrustRefreshIncomplete()
    {
        ScheduleTrustRetry();
        if (Interlocked.Exchange(ref _trustRefreshFailing, 1) == 0)
        {
            LogTrustSnapshotIncomplete(Volatile.Read(ref _trustRefreshLogger));
        }
    }

    private void RecordTrustRefreshFailure(Exception exception)
    {
        ScheduleTrustRetry();
        if (Interlocked.Exchange(ref _trustRefreshFailing, 1) == 0)
        {
            LogTrustSnapshotRefreshFailed(Volatile.Read(ref _trustRefreshLogger), exception);
        }
    }

    private void ScheduleTrustRetry()
    {
        Interlocked.Exchange(ref _trustRefreshFailedAt, Volatile.Read(ref _trustRetryClock).GetTimestamp());
        Volatile.Write(ref _trustRefreshPending, 1);
    }

    private void MarkObserved(long localWrites)
    {
        Interlocked.Exchange(ref _observedLocalWrites, localWrites);
        Interlocked.Exchange(ref _observedAt, TimeProvider.System.GetTimestamp());
    }

    public void Dispose() => _gate.Dispose();

    [LoggerMessage(EventId = 10433, Level = LogLevel.Warning,
        Message = "Client certificate trust snapshot refresh could not read all stored profiles; keeping the previous TLS snapshot and retrying on later polls.")]
    private static partial void LogTrustSnapshotIncomplete(ILogger logger);

    [LoggerMessage(EventId = 10434, Level = LogLevel.Warning,
        Message = "Client certificate trust snapshot refresh failed; keeping the previous TLS snapshot and retrying on later polls.")]
    private static partial void LogTrustSnapshotRefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 10435, Level = LogLevel.Information,
        Message = "Client certificate trust snapshot refresh recovered.")]
    private static partial void LogTrustSnapshotRefreshRecovered(ILogger logger);
}
