// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Honua.Server.Features.HealthCheck;

// Surfaces reverse-proxy / external-URL trust mismatches and actionable remediation hints
// in admin deep-health and ops-health checks without relaxing trusted proxy enforcement.
internal sealed class ReverseProxyUrlHealthCheck(
    ReverseProxyDiagnosticsTracker tracker) : IHealthCheck
{
    internal const string CheckName = "reverse-proxy-url";

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var snapshot = tracker.GetSnapshot();
        var data = BuildData(snapshot);

        if (snapshot.HasMismatch)
        {
            var reasons = string.Join(", ", snapshot.MismatchReasons);
            var description =
                $"Reverse-proxy URL mismatch detected ({reasons}). " +
                $"Remediation: {snapshot.RemediationHint}";
            return Task.FromResult(HealthCheckResult.Degraded(description, data: data));
        }

        if (snapshot.StartupWarnings.Count > 0)
        {
            var advisories = string.Join(", ", snapshot.StartupWarnings);
            var description =
                $"Reverse-proxy configuration advisory ({advisories}). " +
                $"Remediation: {snapshot.RemediationHint}";
            return Task.FromResult(HealthCheckResult.Degraded(description, data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            "Reverse-proxy and external URL configuration is healthy.",
            data));
    }

    private static Dictionary<string, object> BuildData(ReverseProxyDiagnosticsSnapshot snapshot)
    {
        var data = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["mismatch_detected"] = snapshot.HasMismatch,
            ["mismatch_count"] = snapshot.MismatchCount,
            ["forwarded_headers_enabled"] = snapshot.ForwardedHeadersEnabled,
            ["has_trusted_proxies"] = snapshot.HasTrustedProxies,
            ["has_configured_public_base_url"] = snapshot.HasConfiguredPublicBaseUrl,
            ["observed_forwarded_proto_https"] = snapshot.ObservedForwardedProtoHttps,
            ["observed_forwarded_host"] = snapshot.ObservedForwardedHost,
        };

        AddOptionalFields(data, snapshot);
        return data;
    }

    private static void AddOptionalFields(
        Dictionary<string, object> data,
        ReverseProxyDiagnosticsSnapshot snapshot)
    {
        if (snapshot.MismatchReasons.Count > 0)
        {
            data["mismatch_reasons"] = string.Join(", ", snapshot.MismatchReasons);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.EffectiveScheme))
        {
            data["effective_scheme"] = snapshot.EffectiveScheme;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.ResolvedBaseUrl))
        {
            data["resolved_base_url"] = snapshot.ResolvedBaseUrl;
        }

        if (snapshot.LastDetectedAtUtc is { } detectedAt)
        {
            data["last_detected_at"] = detectedAt.ToString("o", CultureInfo.InvariantCulture);
        }

        if (snapshot.StartupWarnings.Count > 0)
        {
            data["startup_warnings"] = string.Join(", ", snapshot.StartupWarnings);
        }

        if (!string.IsNullOrWhiteSpace(snapshot.RemediationHint))
        {
            data["remediation_hint"] = snapshot.RemediationHint;
        }
    }
}
