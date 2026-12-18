// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.RateLimiting;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// The trusted forwarded-headers middleware has already rewritten RemoteIpAddress, so forwarded headers are never read here.
// Valid managed API keys are verified before source-IP refusal so anonymous failures behind a shared or unconfigured proxy cannot lock them out.
// A request with no client address is neither counted nor refused: grouping those under one key would let one caller lock out all of them.
internal sealed class AuthenticationAttemptGate(
    IAuthenticationFailureLimiter limiter,
    IOptions<AuthenticationFailureLimiterOptions> options,
    ILogger<AuthenticationAttemptGate> logger)
{
    private readonly AuthenticationFailureLimiterOptions _options = options.Value;
    private readonly IPNetwork[] _exemptNetworks = [.. options.Value.ExemptNetworks.Select(network => IPNetwork.Parse(network))];
    private int _missingAddressReported;
    private int _untrustedProxyReported;

    internal static bool HasUntrustedForwardingHeaders(HttpContext? context)
    {
        if (context is null)
        {
            return false;
        }

        var hasForwardingHeader = context.Request.Headers.ContainsKey("X-Forwarded-For")
            || context.Request.Headers.ContainsKey("Forwarded");
        if (!hasForwardingHeader)
        {
            return false;
        }

        if (!context.Items.TryGetValue(ClientCertificateHttpContextItems.OriginalProxyPeerIpAddress, out var recorded))
        {
            return true;
        }

        return recorded is IPAddress originalPeer
            && Equals(NormalizeAddress(originalPeer), NormalizeAddress(context.Connection.RemoteIpAddress));
    }

    private static IPAddress? NormalizeAddress(IPAddress? address)
        => address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    internal void ReportUntrustedProxyIfPresent(HttpContext? context)
    {
        if (HasUntrustedForwardingHeaders(context)
            && Interlocked.Exchange(ref _untrustedProxyReported, 1) == 0)
        {
            AuthenticationLog.AuthenticationSourceIsConnectionAddress(logger);
        }
    }

    // Checks a refusal without reserving an in-flight slot.
    public TimeSpan? RefusalFor(IPAddress? client)
        => TrackedSource(client) is { } source ? limiter.RefusalFor(source) : null;

    public AuthenticationAttempt Begin(IPAddress? client, string credential)
    {
        if (TrackedSource(client) is not { } source)
        {
            return AuthenticationAttempt.Untracked();
        }

        var key = new AuthenticationAttemptKey(source, StringComparer.Ordinal.GetHashCode(credential));
        var admission = limiter.TryBeginAttempt(key);
        return admission.Admitted
            ? AuthenticationAttempt.Tracked(limiter, key)
            : AuthenticationAttempt.Refused(admission.RetryAfter);
    }

    private string? TrackedSource(IPAddress? client)
    {
        if (!_options.Enabled)
        {
            return null;
        }

        if (client is null)
        {
            ReportMissingAddressOnce();
            return null;
        }

        var address = client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client;
        return _exemptNetworks.Any(network => network.Contains(address)) ? null : ClientAddressPartition.From(address);
    }

    private void ReportMissingAddressOnce()
    {
        if (Interlocked.Exchange(ref _missingAddressReported, 1) == 0)
        {
            AuthenticationLog.AuthenticationSourceUnavailable(logger);
        }
    }
}

// Disposing ends the attempt; it counts as a failure only after CountFailure.
internal sealed class AuthenticationAttempt : IDisposable
{
    private readonly IAuthenticationFailureLimiter? _limiter;
    private readonly AuthenticationAttemptKey _key;
    private AuthenticationAttemptOutcome _outcome;
    private bool _ended;

    private AuthenticationAttempt(IAuthenticationFailureLimiter? limiter, AuthenticationAttemptKey key, TimeSpan? retryAfter)
    {
        _limiter = limiter;
        _key = key;
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }

    internal static AuthenticationAttempt Untracked() => new(null, default, null);

    internal static AuthenticationAttempt Refused(TimeSpan retryAfter) => new(null, default, retryAfter);

    internal static AuthenticationAttempt Tracked(IAuthenticationFailureLimiter limiter, AuthenticationAttemptKey key) => new(limiter, key, null);

    public void CountFailure() => _outcome = AuthenticationAttemptOutcome.Failed;

    public void Dispose()
    {
        if (_limiter is null || _ended)
        {
            return;
        }

        _ended = true;
        _limiter.EndAttempt(_key, _outcome);
    }
}

internal static class TooManyAttemptsResponse
{
    private const string Detail = "Too many failed authentication attempts. Try again later. " +
        $"Operators change this lockout with {AuthenticationFailureLimiterOptions.SectionName} " +
        "(Threshold, Window, BlockDuration, ExemptNetworks).";

    internal static IResult Create(HttpContext context, TimeSpan retryAfter)
        => StandardErrorHelpers.CreateTooManyRequests(context, Detail, Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)));
}
