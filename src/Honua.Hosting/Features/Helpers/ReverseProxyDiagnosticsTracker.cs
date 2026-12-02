// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Helpers;

internal sealed record ReverseProxyDiagnosticsSnapshot
{
    public bool HasMismatch { get; init; }
    public long MismatchCount { get; init; }
    public required IReadOnlyList<string> MismatchReasons { get; init; }
    public string? EffectiveScheme { get; init; }
    public string? ResolvedBaseUrl { get; init; }
    public bool ForwardedHeadersEnabled { get; init; }
    public bool HasTrustedProxies { get; init; }
    public bool HasConfiguredPublicBaseUrl { get; init; }
    public bool ObservedForwardedProtoHttps { get; init; }
    public bool ObservedForwardedHost { get; init; }
    public DateTimeOffset? LastDetectedAtUtc { get; init; }
    public required IReadOnlyList<string> StartupWarnings { get; init; }
    public string? RemediationHint { get; init; }
}

// Passively observes reverse-proxy headers vs. effective request scheme and BaseUrlResolver output
// without relaxing trusted proxy rules or trusting arbitrary X-Forwarded-* headers.
internal sealed class ReverseProxyDiagnosticsTracker
{
    private const string ForwardedProtoHeader = "X-Forwarded-Proto";
    private const string ForwardedHostHeader = "X-Forwarded-Host";
    private static readonly object PreForwardedObservationKey = new();
    private static readonly TimeSpan WarningLogCooldown = TimeSpan.FromMinutes(5);

    private readonly ILogger<ReverseProxyDiagnosticsTracker> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();

    private readonly bool _forwardedHeadersEnabled;
    private readonly bool _hasTrustedProxies;
    private readonly string? _customProtoHeaderName;
    private readonly bool _hasConfiguredPublicBaseUrl;
    private readonly string? _configuredPublicBaseUrl;
    private readonly bool _oidcSignInEnabled;
    private readonly bool _hasAdminAuthCallbackUri;

    private long _mismatchCount;
    private string[] _mismatchReasons = [];
    private string? _effectiveScheme;
    private string? _resolvedBaseUrl;
    private bool _observedForwardedProtoHttps;
    private bool _observedForwardedHost;
    private DateTimeOffset? _lastDetectedAtUtc;
    private DateTimeOffset? _lastWarningLoggedAtUtc;
    private string[] _startupWarnings = [];
    private string? _startupRemediationHint;
    private string? _runtimeRemediationHint;

    public ReverseProxyDiagnosticsTracker(
        IConfiguration configuration,
        ILogger<ReverseProxyDiagnosticsTracker> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;

        _forwardedHeadersEnabled = configuration.GetValue<bool>("ForwardedHeaders:Enabled");
        _hasTrustedProxies = HasAnyConfiguredEntry(configuration, "ForwardedHeaders:KnownProxies")
            || HasAnyConfiguredEntry(configuration, "ForwardedHeaders:KnownNetworks");
        var protoHeader = configuration["ForwardedHeaders:ProtoHeaderName"];
        _customProtoHeaderName = string.IsNullOrWhiteSpace(protoHeader) ? null : protoHeader.Trim();
        _hasConfiguredPublicBaseUrl = BaseUrlResolver.TryGetConfiguredBaseUrl(configuration, out var baseUrl);
        _configuredPublicBaseUrl = _hasConfiguredPublicBaseUrl ? baseUrl : null;

        var oidcOptions = new OidcAuthenticationOptions();
        OidcAuthenticationExtensions.BindOptions(
            configuration.GetSection(OidcAuthenticationOptions.SectionName),
            oidcOptions);
        _oidcSignInEnabled = OidcAuthenticationExtensions.HasUsableSignInProvider(oidcOptions);
        _hasAdminAuthCallbackUri = !string.IsNullOrWhiteSpace(oidcOptions.AdminAuthCallbackUri);
    }

    public void EvaluateStartupConfiguration()
    {
        var warnings = new List<string>();
        var hints = new List<string>();

        EvaluateForwardedHeadersStartup(warnings, hints);
        EvaluatePublicBaseUrlStartup(warnings, hints);

        lock (_gate)
        {
            _startupWarnings = warnings.ToArray();
            _startupRemediationHint = hints.Count > 0 ? string.Join(" ", hints) : null;
        }
    }

    private void EvaluateForwardedHeadersStartup(List<string> warnings, List<string> hints)
    {
        if (!_forwardedHeadersEnabled || _hasTrustedProxies)
        {
            return;
        }

        RecordStartupAdvisory(
            warnings,
            hints,
            ("forwarded_headers_without_trusted_proxies",
             "ForwardedHeaders:Enabled is true, but neither ForwardedHeaders:KnownProxies nor " +
             "ForwardedHeaders:KnownNetworks is configured (only loopback proxies are trusted by default). " +
             "Add your reverse proxy IP or CIDR via ForwardedHeaders__KnownProxies or " +
             "ForwardedHeaders__KnownNetworks rather than trusting all proxies."));
    }

    private void EvaluatePublicBaseUrlStartup(List<string> warnings, List<string> hints)
    {
        if (_oidcSignInEnabled && !_hasConfiguredPublicBaseUrl && !_hasAdminAuthCallbackUri)
        {
            RecordStartupAdvisory(
                warnings,
                hints,
                ("oidc_without_public_base_url",
                 "OIDC authentication is enabled, but Public:BaseUrl (PUBLIC_BASE_URL) is not configured. " +
                 "Set PUBLIC_BASE_URL (or Public__BaseUrl) to your external https:// URL so OIDC redirect_uri " +
                 "callbacks and paginated links do not resolve to localhost or internal container hosts."));
        }

        if (_hasConfiguredPublicBaseUrl && ReverseProxyHostClassifier.IsNonLoopbackHttpUrl(_configuredPublicBaseUrl!))
        {
            RecordStartupAdvisory(
                warnings,
                hints,
                ("public_base_url_uses_http",
                 "Public:BaseUrl (PUBLIC_BASE_URL) uses an http:// scheme on a non-loopback host. " +
                 "Behind a TLS-terminating reverse proxy, update PUBLIC_BASE_URL (Public__BaseUrl) to https://."));
        }
    }

    private void RecordStartupAdvisory(
        List<string> warnings,
        List<string> hints,
        (string Advisory, string Hint) entry)
    {
        warnings.Add(entry.Advisory);
        hints.Add(entry.Hint);
        ReverseProxyDiagnosticsLog.StartupProxyConfigurationWarning(_logger, entry.Advisory, entry.Hint);
    }

    // Captures raw forwarded-header presence before UseForwardedHeaders() consumes trusted
    // single-hop headers, without modifying headers or relaxing trusted proxy enforcement.
    public void CapturePreForwardedHeaders(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var observed = ReadForwardedHeaders(context.Request);
        if (observed.HasAny)
        {
            context.Items[PreForwardedObservationKey] = observed;
        }
    }

    public void ObserveRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        var postForwarded = ReadForwardedHeaders(request);
        var observed = MergePreForwardedObservation(context, postForwarded);
        if (!observed.HasAny)
        {
            return;
        }

        var effectiveScheme = string.IsNullOrWhiteSpace(request.Scheme) ? Uri.UriSchemeHttp : request.Scheme;
        var resolvedBaseUrl = ResolveEffectiveBaseUrl(request);
        var reasons = EvaluateMismatchReasons(observed, effectiveScheme, resolvedBaseUrl);
        if (reasons.Count == 0)
        {
            return;
        }

        var remediationHint = BuildRemediationHint(reasons);
        RecordMismatch(new MismatchObservation
        {
            Reasons = reasons.ToArray(),
            EffectiveScheme = effectiveScheme,
            ResolvedBaseUrl = resolvedBaseUrl,
            ObservedForwardedProtoHttps = observed.ForwardedProtoHttps,
            ObservedForwardedHost = observed.ForwardedExternalHost,
            RemediationHint = remediationHint,
        });
    }

    private ForwardedHeaderObservation ReadForwardedHeaders(HttpRequest request) => new()
    {
        ForwardedProtoHttps = HasForwardedProtoHttps(request),
        ForwardedExternalHost = HasExternalForwardedHost(request),
    };

    private static ForwardedHeaderObservation MergePreForwardedObservation(
        HttpContext context,
        ForwardedHeaderObservation postForwarded)
    {
        if (context.Items.TryGetValue(PreForwardedObservationKey, out var stored)
            && stored is ForwardedHeaderObservation preForwarded)
        {
            return new ForwardedHeaderObservation
            {
                ForwardedProtoHttps = preForwarded.ForwardedProtoHttps || postForwarded.ForwardedProtoHttps,
                ForwardedExternalHost = preForwarded.ForwardedExternalHost || postForwarded.ForwardedExternalHost,
            };
        }

        return postForwarded;
    }

    public ReverseProxyDiagnosticsSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new ReverseProxyDiagnosticsSnapshot
            {
                HasMismatch = _mismatchCount > 0,
                MismatchCount = _mismatchCount,
                MismatchReasons = _mismatchReasons,
                EffectiveScheme = _effectiveScheme,
                ResolvedBaseUrl = _resolvedBaseUrl,
                ForwardedHeadersEnabled = _forwardedHeadersEnabled,
                HasTrustedProxies = _hasTrustedProxies,
                HasConfiguredPublicBaseUrl = _hasConfiguredPublicBaseUrl,
                ObservedForwardedProtoHttps = _observedForwardedProtoHttps,
                ObservedForwardedHost = _observedForwardedHost,
                LastDetectedAtUtc = _lastDetectedAtUtc,
                StartupWarnings = _startupWarnings,
                RemediationHint = _runtimeRemediationHint ?? _startupRemediationHint,
            };
        }
    }

    private string ResolveEffectiveBaseUrl(HttpRequest request)
    {
        if (request.HttpContext.RequestServices?.GetService<IConfiguration>() is not null)
        {
            return BaseUrlResolver.GetBaseUrl(request);
        }

        if (_hasConfiguredPublicBaseUrl && _configuredPublicBaseUrl is not null)
        {
            return _configuredPublicBaseUrl;
        }

        var scheme = string.IsNullOrWhiteSpace(request.Scheme) ? Uri.UriSchemeHttp : request.Scheme;
        var host = request.Host.HasValue ? request.Host.Value : "localhost";
        var pathBase = request.PathBase.HasValue ? request.PathBase.Value!.TrimEnd('/') : string.Empty;
        return $"{scheme}://{host}{pathBase}";
    }

    private static List<string> EvaluateMismatchReasons(
        ForwardedHeaderObservation observed,
        string effectiveScheme,
        string resolvedBaseUrl)
    {
        var reasons = new List<string>(capacity: 3);
        if (observed.ForwardedProtoHttps && !string.Equals(effectiveScheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add("forwarded_proto_https_ignored");
        }

        if (observed.ForwardedProtoHttps && ReverseProxyHostClassifier.UsesHttpScheme(resolvedBaseUrl))
        {
            reasons.Add("resolved_base_url_http");
        }

        if (observed.HasAny && ReverseProxyHostClassifier.IsInternalOrLocalBaseUrl(resolvedBaseUrl))
        {
            reasons.Add("resolved_base_url_internal_host");
        }

        return reasons;
    }

    private string BuildRemediationHint(IReadOnlyList<string> reasons)
    {
        var parts = new List<string>(capacity: 3);
        var schemeIgnored = reasons.Contains("forwarded_proto_https_ignored", StringComparer.Ordinal);

        if (schemeIgnored)
        {
            parts.Add(BuildForwardedHeadersHint());
        }

        if (reasons.Contains("resolved_base_url_internal_host", StringComparer.Ordinal))
        {
            parts.Add(
                "Set PUBLIC_BASE_URL (or Public__BaseUrl) to your external https:// URL so BaseUrlResolver " +
                "generates external OIDC redirect_uri callbacks and OGC/STAC links instead of internal hosts.");
        }
        else if (reasons.Contains("resolved_base_url_http", StringComparer.Ordinal) && _hasConfiguredPublicBaseUrl)
        {
            parts.Add(
                "Update PUBLIC_BASE_URL (or Public__BaseUrl) from http:// to https:// to match TLS termination at your reverse proxy.");
        }

        return string.Join(" ", parts);
    }

    private string BuildForwardedHeadersHint()
    {
        if (!_forwardedHeadersEnabled)
        {
            return "Enable ForwardedHeaders__Enabled=true and add your reverse proxy IP or CIDR to " +
                   "ForwardedHeaders__KnownProxies or ForwardedHeaders__KnownNetworks (do not blindly trust all proxies).";
        }

        if (!_hasTrustedProxies)
        {
            return "ForwardedHeaders:Enabled is true, but no trusted proxies or networks are configured " +
                   "(only loopback is trusted by default). Add your proxy IP or CIDR to " +
                   "ForwardedHeaders__KnownProxies or ForwardedHeaders__KnownNetworks.";
        }

        return "Verify your reverse proxy peer IP is included in ForwardedHeaders__KnownNetworks or " +
               "ForwardedHeaders__KnownProxies, increase ForwardedHeaders__ForwardLimit for multi-hop proxies " +
               "(e.g., CDN + ALB), and set ForwardedHeaders__ProtoHeaderName if your edge sends a custom header " +
               "such as CloudFront-Forwarded-Proto.";
    }

    private void RecordMismatch(MismatchObservation observation)
    {
        var now = _timeProvider.GetUtcNow();
        var shouldLog = false;

        lock (_gate)
        {
            _mismatchCount++;
            _mismatchReasons = observation.Reasons;
            _effectiveScheme = observation.EffectiveScheme;
            _resolvedBaseUrl = observation.ResolvedBaseUrl;
            _observedForwardedProtoHttps |= observation.ObservedForwardedProtoHttps;
            _observedForwardedHost |= observation.ObservedForwardedHost;
            _lastDetectedAtUtc = now;
            _runtimeRemediationHint = observation.RemediationHint;

            if (_lastWarningLoggedAtUtc is null || now - _lastWarningLoggedAtUtc.Value >= WarningLogCooldown)
            {
                _lastWarningLoggedAtUtc = now;
                shouldLog = true;
            }
        }

        if (shouldLog)
        {
            var details =
                $"{string.Join(", ", observation.Reasons)}; scheme='{observation.EffectiveScheme}'; " +
                $"resolved_base_url='{observation.ResolvedBaseUrl}'";
            ReverseProxyDiagnosticsLog.ProxyUrlMismatchDetected(
                _logger,
                details,
                observation.RemediationHint);
        }
    }

    private bool HasForwardedProtoHttps(HttpRequest request)
    {
        if (ReverseProxyHostClassifier.HeaderIndicatesHttps(request.Headers[ForwardedProtoHeader]))
        {
            return true;
        }

        return _customProtoHeaderName is not null
            && !string.Equals(_customProtoHeaderName, ForwardedProtoHeader, StringComparison.OrdinalIgnoreCase)
            && ReverseProxyHostClassifier.HeaderIndicatesHttps(request.Headers[_customProtoHeaderName]);
    }

    private static bool HasExternalForwardedHost(HttpRequest request)
        => ReverseProxyHostClassifier.HeaderHasExternalHost(request.Headers[ForwardedHostHeader]);

    private static bool HasAnyConfiguredEntry(IConfiguration configuration, string sectionPath)
    {
        var entries = configuration.GetSection(sectionPath).Get<string[]>();
        return entries is not null && entries.Any(static entry => !string.IsNullOrWhiteSpace(entry));
    }

    private readonly record struct ForwardedHeaderObservation
    {
        public bool ForwardedProtoHttps { get; init; }
        public bool ForwardedExternalHost { get; init; }
        public bool HasAny => ForwardedProtoHttps || ForwardedExternalHost;
    }

    private readonly record struct MismatchObservation
    {
        public required string[] Reasons { get; init; }
        public required string EffectiveScheme { get; init; }
        public required string ResolvedBaseUrl { get; init; }
        public bool ObservedForwardedProtoHttps { get; init; }
        public bool ObservedForwardedHost { get; init; }
        public required string RemediationHint { get; init; }
    }
}
