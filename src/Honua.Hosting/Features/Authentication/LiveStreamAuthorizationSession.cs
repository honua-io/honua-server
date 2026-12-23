// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Microsoft.AspNetCore.Authentication;

namespace Honua.Infrastructure.Authentication;

// One admitted stream's authorization: the admission check, event-driven refreshes, the expiry
// monitor and the single transition to an ended authorization.
internal sealed class LiveStreamAuthorizationSession : IDisposable
{
    // Coordinate revalidation failure with normal endpoint completion.
    private const int StreamRunning = 0;
    private const int StreamEnded = 1;
    private const int StreamCompleted = 2;

    private readonly HttpContext _context;
    private readonly string? _scheme;
    private readonly TimeSpan _checkBudget;
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    private int _outcome = StreamRunning;
    private int _refreshDenied;
    private LiveStreamSecurityRegistry? _registry;

    // A null scheme admits an anonymous stream, whose grants are re-read without reauthentication.
    internal LiveStreamAuthorizationSession(HttpContext context, string? scheme)
    {
        _context = context;
        _scheme = scheme;
        Lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        MonitorStop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        // A resource check reads storage, so it extends the deadline; stopping the stream still cancels it.
        _checkBudget = context.GetEndpoint()?.Metadata.GetMetadata<ILiveStreamResourceAuthorization>() is null
            ? LiveStreamAuthorizationFilter.RevalidationInterval
            : LiveStreamAuthorizationFilter.RevalidationInterval + LiveStreamAuthorizationFilter.ResourceRevalidationBudget;
        Policies = new LiveStreamPolicyRefreshFeature { RevalidateAsync = RefreshAdmissionAsync };
        PortalAudienceSnapshot.Attach(context);
        ExpiresAt = ResolveExpiry(context, scheme);
    }

    internal CancellationTokenSource Lifetime { get; }

    internal CancellationTokenSource MonitorStop { get; }

    internal LiveStreamPolicyRefreshFeature Policies { get; }

    internal LiveStreamAuthorizationFilter.RetainedWebSocketFeature? GuardedFeature { get; init; }

    internal DateTimeOffset? ExpiresAt { get; }

    internal bool Ended => Volatile.Read(ref _outcome) == StreamEnded;

    // Record completion before stopping the monitor, so a late failed
    // check cannot change an endpoint outcome that already completed.
    internal void MarkCompleted() => Interlocked.CompareExchange(ref _outcome, StreamCompleted, StreamRunning);

    internal LiveStreamSecurityRegistry.Registration? Register(LiveStreamSecurityRegistry? registry)
    {
        _registry = registry;
        return registry?.Register(ResolveIdentity(_context), RefreshAuthorizationAsync, _ => EndAuthorizationAsync());
    }

    internal async Task AdmitAsync(LiveStreamSecurityRegistry.Registration? registration)
    {
        if (ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await EndAuthorizationAsync().ConfigureAwait(false);
        }
        else if (registration is not null)
        {
            // Registration must precede the fresh check: an invalidation already
            // consumed before registration cannot notify this stream.
            await registration.RefreshAsync(MonitorStop.Token).ConfigureAwait(false);
        }
    }

    internal Task RefreshAuthorizationAsync(CancellationToken cancellationToken) =>
        RefreshAdmissionAsync(static _ => Task.FromResult(true), cancellationToken);

    private enum AdmissionVerdict
    {
        Stopped,
        Authorized,
        Denied,
    }

    private async Task RefreshAdmissionAsync(Func<CancellationToken, Task<bool>> pendingPolicy, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, MonitorStop.Token);
        deadline.CancelAfter(_checkBudget);
        var verdict = await EvaluateAdmissionAsync(pendingPolicy, deadline.Token, cancellationToken).ConfigureAwait(false);
        // Reauthentication reports a cancelled check as a failure; a stopped caller is still no verdict.
        if (verdict == AdmissionVerdict.Denied && !IsCallerStopped(cancellationToken))
        {
            await EndAuthorizationAsync().ConfigureAwait(false);
        }
    }

    private async Task<AdmissionVerdict> EvaluateAdmissionAsync(
        Func<CancellationToken, Task<bool>> pendingPolicy,
        CancellationToken deadlineToken,
        CancellationToken callerToken)
    {
        var verdict = AdmissionVerdict.Denied;
        var entered = false;
        try
        {
            await WaitForAdmissionGateAsync(deadlineToken).ConfigureAwait(false);
            entered = true;
            if (Volatile.Read(ref _refreshDenied) != 0 || Ended)
            {
                verdict = AdmissionVerdict.Stopped;
                return verdict;
            }
            var ok = await IsStillAuthorizedAsync(pendingPolicy, deadlineToken).ConfigureAwait(false);
            verdict = ok ? AdmissionVerdict.Authorized : AdmissionVerdict.Denied;
            return verdict;
        }
        catch (OperationCanceledException) when (IsCallerStopped(callerToken))
        {
            verdict = AdmissionVerdict.Stopped;
            return verdict;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return AdmissionVerdict.Denied;
        }
        finally
        {
            RecordDenialIfActive(verdict, callerToken);
            if (entered)
            {
                _admissionGate.Release();
            }
        }
    }

    private void RecordDenialIfActive(AdmissionVerdict verdict, CancellationToken callerToken)
    {
        if (verdict == AdmissionVerdict.Denied && !IsCallerStopped(callerToken))
        {
            Volatile.Write(ref _refreshDenied, 1);
        }
    }

    private bool IsCallerStopped(CancellationToken cancellationToken)
        => MonitorStop.IsCancellationRequested || cancellationToken.IsCancellationRequested;

    private async Task WaitForAdmissionGateAsync(CancellationToken cancellationToken)
    {
        if (_admissionGate.Wait(0, cancellationToken))
        {
            return;
        }

        Policies.OnRefreshQueued?.Invoke();
        await _admissionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsStillAuthorizedAsync(Func<CancellationToken, Task<bool>> pendingPolicy, CancellationToken cancellationToken)
    {
        if (_scheme is not null
            && !await LiveStreamAuthorizationFilter.RevalidateAsync(_context, _scheme, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await PortalAudienceSnapshot.RefreshAsync(_context, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        return await Policies.RefreshAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false)
            && await pendingPolicy(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task EndAuthorizationAsync()
    {
        if (Interlocked.CompareExchange(ref _outcome, StreamEnded, StreamRunning) != StreamRunning)
        {
            return;
        }

        if (GuardedFeature?.Socket is { } socket)
        {
            await socket.EndAuthorizationAsync().ConfigureAwait(false);
            // Cancelling a receive that is still pending aborts the managed socket, and
            // Kestrel's teardown can then drop the close frame before it leaves: the
            // client saw 1006 instead of 1008. Let the endpoint
            // observe the client's close reply first, bounded by one interval.
            try
            {
                await socket.WaitForCloseReplyAsync(MonitorStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (MonitorStop.IsCancellationRequested)
            {
                // The client is gone or the endpoint finished; nothing remains to wait for.
            }
        }

        await Lifetime.CancelAsync().ConfigureAwait(false);
    }

    // Expiry is enforced on every tick; reauthentication runs on the tick only while no
    // security-event consumer refreshes this task's streams.
    internal async Task MonitorAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(LiveStreamAuthorizationFilter.RevalidationInterval);
            while (await timer.WaitForNextTickAsync(MonitorStop.Token).ConfigureAwait(false))
            {
                if (ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    await EndAuthorizationAsync().ConfigureAwait(false);
                    return;
                }

                if (_registry?.HasConsumer != true)
                {
                    await RefreshAuthorizationAsync(MonitorStop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (MonitorStop.IsCancellationRequested)
        {
            // Endpoint completion or client disconnect.
        }
    }

    private static LiveStreamIdentity ResolveIdentity(HttpContext context)
    {
        var credential = context.Features.Get<LiveStreamCredentialFeature>();
        var principal = context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? context.User.FindFirst("sub")?.Value;
        var keyId = context.User.FindFirst("api_key_id")?.Value;
        return new LiveStreamIdentity(principal, keyId is null
            ? credential?.Credential : new LiveStreamCredential("AdminApiKey", keyId), credential?.BackingCredential);
    }

    // The earliest bound the admitted credential carries: its own expiry, a client certificate's
    // NotAfter, or the principal's exp claim.
    private static DateTimeOffset? ResolveExpiry(HttpContext context, string? scheme)
    {
        var expiresAt = context.Features.Get<LiveStreamCredentialFeature>()?.ExpiresAt
            ?? context.Features.Get<LiveStreamAdmissionFeature>()?.ExpiresAt
            ?? context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
        if (scheme == ClientCertificateAuthenticationDefaults.AuthenticationScheme
            && context.Items[ClientCertificateHttpContextItems.ExtractionResult] is ClientCertificateExtractionResult
            { Certificate: { } certificate })
        {
            var certificateExpiry = new DateTimeOffset(certificate.NotAfter.ToUniversalTime());
            expiresAt = expiresAt is null || certificateExpiry < expiresAt ? certificateExpiry : expiresAt;
        }

        if (expiresAt is null && long.TryParse(context.User.FindFirst("exp")?.Value,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            expiresAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return expiresAt;
    }

    public void Dispose()
    {
        Lifetime.Dispose();
        MonitorStop.Dispose();
        _admissionGate.Dispose();
    }
}
