// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;

namespace Honua.Core.Features.EmbedGovernance.Domain;

public static class EmbedPolicyEvaluator
{
    private static readonly string[] _defaultCapabilities = ["view", "search", "identify"];
    private static readonly SearchValues<char> _disallowedOriginAuthorityChars = SearchValues.Create("/\\?#@");

    public static EmbedPolicyDecision Evaluate(EmbedKeyRecord key, EmbedPolicyRequest request, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);

        var accessDecision = EvaluateKeyAndOrigin(key, request, now);
        if (!accessDecision.Allowed)
        {
            return accessDecision;
        }

        var scopeDecision = EvaluateEventScope(key, request);
        if (!scopeDecision.Allowed)
        {
            return scopeDecision;
        }

        return EvaluateRateLimit(key, request);
    }

    public static EmbedPolicyDecision EvaluateRequestAccess(
        EmbedKeyRecord key,
        EmbedPolicyRequest request,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);

        var accessDecision = EvaluateKeyAndOrigin(key, request, now);
        if (!accessDecision.Allowed)
        {
            return accessDecision;
        }

        return EvaluateRateLimit(key, request);
    }

    public static EmbedPolicyDecision EvaluateEventScope(EmbedKeyRecord key, EmbedPolicyRequest request)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        var scope = key.Scope;

        if (!IsMemberAllowed(request.ServiceId, scope.AllowedServiceOrigins))
        {
            return EmbedPolicyDecision.Deny(
                EmbedPolicyDenyReason.ServiceNotAllowed,
                $"service '{request.ServiceId}' is not allowed for this key");
        }

        if (!IsMemberAllowed(request.ContentId, scope.AllowedContentIds))
        {
            return EmbedPolicyDecision.Deny(
                EmbedPolicyDenyReason.ContentNotAllowed,
                $"content '{request.ContentId}' is not allowed for this key");
        }

        if (!string.IsNullOrWhiteSpace(scope.TenantId)
            && !string.IsNullOrWhiteSpace(request.TenantId)
            && !string.Equals(scope.TenantId, request.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return EmbedPolicyDecision.Deny(
                EmbedPolicyDenyReason.TenantMismatch,
                "request tenant does not match the key's bound tenant");
        }

        return EmbedPolicyDecision.Allow;
    }

    public static EmbedPolicyDecision EvaluateKeyAndOrigin(
        EmbedKeyRecord key,
        EmbedPolicyRequest request,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (key.GetStatus(now) != EmbedKeyStatus.Active)
        {
            return EmbedPolicyDecision.Deny(EmbedPolicyDenyReason.KeyInactive, "embed key is not active");
        }

        if (!IsOriginAllowed(request.Origin, key.Scope.AllowedEmbedOrigins))
        {
            return EmbedPolicyDecision.Deny(
                EmbedPolicyDenyReason.OriginNotAllowed,
                $"origin '{request.Origin ?? "(none)"}' is not allowed for this key");
        }

        return EmbedPolicyDecision.Allow;
    }

    private static EmbedPolicyDecision EvaluateRateLimit(EmbedKeyRecord key, EmbedPolicyRequest request)
    {
        var scope = key.Scope;
        if (scope.RateLimitRequestsPerWindow > 0
            && request.RequestsConsumedInWindow > scope.RateLimitRequestsPerWindow)
        {
            return EmbedPolicyDecision.Deny(
                EmbedPolicyDenyReason.RateLimited,
                "embed key has exceeded its rate budget for the current window");
        }

        return EmbedPolicyDecision.Allow;
    }

    public static EmbedPolicy BuildPolicy(EmbedKeyRecord key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var scope = key.Scope;

        return new EmbedPolicy
        {
            IntegrationId = scope.IntegrationId,
            TenantId = scope.TenantId,
            Edition = scope.Edition,
            AllowedOrigins = scope.AllowedEmbedOrigins,
            AllowedServices = scope.AllowedServiceOrigins,
            AllowedContentIds = scope.AllowedContentIds,
            Capabilities = _defaultCapabilities,
            RateLimit = new EmbedRateLimitPolicy
            {
                RequestsPerWindow = scope.RateLimitRequestsPerWindow,
                WindowSeconds = (int)Math.Max(1, scope.RateLimitWindow.TotalSeconds),
            },
        };
    }

    public static string? NormalizeOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return null;
        }

        var trimmed = origin.Trim();
        // Allow at most a single trailing slash (e.g. "https://app.example.com/").
        if (trimmed.EndsWith('/'))
        {
            trimmed = trimmed[..^1];
        }

        var schemeSep = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep <= 0)
        {
            return null;
        }

        var afterScheme = trimmed.AsSpan(schemeSep + 3);
        if (afterScheme.IndexOfAny(_disallowedOriginAuthorityChars) >= 0)
        {
            return null;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal)
            || !IsValidOriginHost(uri))
        {
            return null;
        }

        var authority = uri.IsDefaultPort
            ? uri.Host
            : $"{uri.Host}:{uri.Port}";
        return $"{uri.Scheme}://{authority}".ToLowerInvariant();
    }

    private static bool IsOriginAllowed(string? origin, IReadOnlyList<string> allowed)
    {
        // Origins are security critical: an empty allow-list denies everything,
        // and a request without an Origin header cannot satisfy a restricted key.
        if (allowed.Count == 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(origin))
        {
            return allowed.Any(static entry => entry.Trim() == "*");
        }

        var normalized = NormalizeOrigin(origin);
        if (normalized is null)
        {
            return false;
        }

        var host = HostOf(normalized);

        foreach (var candidate in allowed.Select(static entry => entry.Trim()))
        {
            if (candidate.Length == 0)
            {
                continue;
            }

            if (candidate == "*")
            {
                return true;
            }

            if (candidate.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = candidate[1..].ToLowerInvariant(); // ".example.com"
                if (suffix.Length > 1
                    && host is not null
                    && host.Length > suffix.Length
                    && host.EndsWith(suffix, StringComparison.Ordinal))
                {
                    var prefix = host[..^suffix.Length];
                    if (IsValidDnsName(prefix))
                    {
                        return true;
                    }
                }

                continue;
            }

            var candidateNormalized = NormalizeOrigin(candidate);
            if (candidateNormalized is not null
                && string.Equals(candidateNormalized, normalized, StringComparison.Ordinal))
            {
                return true;
            }

            // Allow a bare host entry (no scheme) to match the request host.
            if (host is not null
                && !candidate.Contains("://", StringComparison.Ordinal)
                && string.Equals(candidate.ToLowerInvariant(), host, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMemberAllowed(string? value, IReadOnlyList<string> allowed)
    {
        // Service/content lists narrow when populated, allow-all when empty.
        if (allowed.Count == 0)
        {
            return true;
        }

        if (allowed.Any(static entry => entry.Trim() == "*"))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            // A restricted list cannot be satisfied by an unspecified value.
            return false;
        }

        return allowed.Any(entry => string.Equals(entry.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static string? HostOf(string normalizedOrigin)
        => Uri.TryCreate(normalizedOrigin, UriKind.Absolute, out var uri)
            ? uri.Host.ToLowerInvariant()
            : null;

    private static bool IsValidOriginHost(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        return uri.HostNameType switch
        {
            UriHostNameType.IPv4 or UriHostNameType.IPv6 => true,
            UriHostNameType.Dns => IsValidDnsName(uri.IdnHost),
            _ => false,
        };
    }

    private static bool IsValidDnsName(string host)
    {
        if (string.IsNullOrEmpty(host) || host[0] == '.' || host[^1] == '.')
        {
            return false;
        }

        var labelLength = 0;
        for (var i = 0; i < host.Length; i++)
        {
            var c = host[i];
            if (c == '.')
            {
                if (labelLength == 0 || host[i - 1] == '-')
                {
                    return false;
                }

                labelLength = 0;
                continue;
            }

            if (labelLength == 0 && c == '-')
            {
                return false;
            }

            if (!((c >= 'a' && c <= 'z')
                || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9')
                || c == '-'))
            {
                return false;
            }

            labelLength++;
            if (labelLength > 63)
            {
                return false;
            }
        }

        return labelLength > 0 && host[^1] != '-';
    }
}
