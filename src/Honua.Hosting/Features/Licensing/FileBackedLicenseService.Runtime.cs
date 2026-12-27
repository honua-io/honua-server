// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Domain;

namespace Honua.Infrastructure.Licensing;

internal sealed partial class FileBackedLicenseService
{
    internal static readonly TimeSpan RevalidationInterval = TimeSpan.FromMinutes(1);
    private readonly object _runtimeLock = new();
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _expiryTimer;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<CancellationTokenSource> _retiredCancellations = [];
    private CancellationTokenSource _operationCancellation = new();
    private bool _operationCancellationScheduled;
    private Task? _revalidationTask;
    private bool _suppressExpiryWarnings;
    private string? _unreadableLicenseSecret;
    private bool _disposed;

    public bool IsBlocked => GetSnapshot() is { Edition: > HonuaEdition.Community, IsValid: false };

    public CancellationToken OperationCancellation
    {
        get
        {
            if (GetSnapshot().Edition == HonuaEdition.Community)
            {
                return CancellationToken.None;
            }
            lock (_runtimeLock)
            {
                return _operationCancellation.Token;
            }
        }
    }

    private void EnsureStartupLicense()
    {
        var options = CurrentOptions;
        if (options.Edition is { } declared && !Enum.IsDefined(declared))
        {
            throw new InvalidOperationException("Licensing:Edition must be Community, Pro or Enterprise.");
        }
        if (options.Edition == HonuaEdition.Community)
        {
            return;
        }
        var snapshot = GetSnapshot();
        var paid = options.Edition > HonuaEdition.Community || snapshot.Edition > HonuaEdition.Community ||
            !string.IsNullOrWhiteSpace(options.LicensePath) ||
            !string.IsNullOrWhiteSpace(options.LicenseContent) ||
            !string.IsNullOrWhiteSpace(options.LicenseContentSecretRef);
        if (!paid || (snapshot.IsValid && snapshot.ValidationState == LicenseValidationState.Valid))
        {
            return;
        }
        var edition = options.Edition ?? (snapshot.Edition > HonuaEdition.Community ? snapshot.Edition : HonuaEdition.Pro);
        if (_unreadableLicenseSecret is { } secretFailure
            && snapshot.ValidationState is LicenseValidationState.NoLicenseConfigured or LicenseValidationState.MissingFile)
        {
            throw new InvalidOperationException(
                $"Honua {edition} startup refused: the license secret could not be read ({secretFailure}). Check {LicenseOptions.SectionName}:{nameof(LicenseOptions.LicenseContentSecretRef)} and the server's access to that secret, then restart. Community fallback is disabled.");
        }

        var state = snapshot.ValidationState switch
        {
            LicenseValidationState.NoLicenseConfigured or LicenseValidationState.MissingFile => "missing",
            LicenseValidationState.Expired => "expired",
            LicenseValidationState.Revoked => "revoked",
            _ => "invalid"
        };
        throw new InvalidOperationException(
            $"Honua {edition} startup refused: license {state}. Install a valid {edition} license in the configured licensing source and restart. Community fallback is disabled.");
    }

    internal async Task RevalidateAsync(CancellationToken cancellationToken)
    {
        // Share the persistence owner's serialization: a reload cannot publish a stale source
        // over a concurrently committed uploaded renewal.
        await _uploadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            GetSnapshot();
            await LoadConfiguredLicenseAsync(LicenseLoadTrigger.Revalidation, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _uploadLock.Release();
        }
    }

    private async Task RunRevalidationAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(RevalidationInterval, _timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await RevalidateAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A source timeout must not permanently stop renewal polling. Enter or maintain the
                    // bounded fail-soft grace window while the independent expiry timer enforces both
                    // the grace deadline and the signed license deadline.
                    LicenseRuntimeLog.RevalidationFailed(_logger, ex.GetType().Name);
                    HandleTransientRevalidationFault($"revalidation-{ex.GetType().Name}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Hosted-service shutdown.
        }
    }

    private CancellationTokenSource ScheduleOperationCancellationLocked()
    {
        _operationCancellationScheduled = true;
        return _operationCancellation;
    }

    private void CancelOperations(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Dispose raced with cancellation after releasing _runtimeLock.
        }
        catch (AggregateException)
        {
            // Cancellation invokes every callback before throwing. Keep the timer/host alive
            // so workers can persist their failures even if a plugin callback misbehaves.
            LicenseRuntimeLog.CancellationCallbackFailed(_logger);
        }
    }
}
