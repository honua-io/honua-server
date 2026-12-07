// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Import;
using Honua.Migration;
using Honua.Import.FileImport;
using Honua.Import.RasterImport;

namespace Honua.Migration;

internal readonly record struct GeoservicesServiceUrlValidationResult(bool IsValid, string? ErrorMessage)
{
    public static GeoservicesServiceUrlValidationResult Success()
        => new(true, null);

    public static GeoservicesServiceUrlValidationResult Failure(string message)
        => new(false, message);
}

internal static class GeoservicesServiceUrlValidation
{
    internal const string InvalidHttpsUrlMessage = "ServiceUrl must be a valid HTTPS URL";
    internal const string EmbeddedCredentialsMessage = "ServiceUrl must not include embedded credentials.";
    internal const string CredentialQueryParameterMessage =
        "ServiceUrl must not include credential query parameters; use the credentials object instead.";
    internal const string InvalidServiceRootMessage =
        "ServiceUrl must target an ArcGIS Service root URL (FeatureServer or MapServer), not a layer/table URL.";
    internal const string DisallowedAddressMessage =
        "ServiceUrl resolves to a private, loopback, or unresolvable network address, which is not allowed.";
    internal const string DisallowedHostMessage =
        "ServiceUrl host is not in the configured Migration:AllowedServiceHostSuffixes allowlist.";
    internal const string TokenUrlInvalidHttpsMessage = "TokenUrl must be a valid HTTPS URL";
    internal const string TokenUrlEmbeddedCredentialsMessage = "TokenUrl must not include embedded credentials.";
    internal const string TokenUrlCredentialQueryParameterMessage =
        "TokenUrl must not include credential query parameters; use the credentials object instead.";
    internal const string TokenUrlDisallowedAddressMessage =
        "TokenUrl resolves to a private, loopback, or unresolvable network address, which is not allowed.";
    internal const string TokenUrlDisallowedHostMessage =
        "TokenUrl host is not in the configured Migration:AllowedServiceHostSuffixes allowlist.";

    private sealed class UrlValidationProfile
    {
        public Func<Uri, string?>? PathValidator { get; init; }

        public required string InvalidHttpsMessage { get; init; }

        public required string EmbeddedCredentialsMessage { get; init; }

        public required string CredentialQueryMessage { get; init; }

        public required string DisallowedAddressMessage { get; init; }

        public required string DisallowedHostMessage { get; init; }
    }

    private static readonly UrlValidationProfile ServiceUrlProfile = new()
    {
        PathValidator = static uri => IsServiceRootUrl(uri) ? null : InvalidServiceRootMessage,
        InvalidHttpsMessage = InvalidHttpsUrlMessage,
        EmbeddedCredentialsMessage = EmbeddedCredentialsMessage,
        CredentialQueryMessage = CredentialQueryParameterMessage,
        DisallowedAddressMessage = DisallowedAddressMessage,
        DisallowedHostMessage = DisallowedHostMessage
    };

    private static readonly UrlValidationProfile TokenUrlProfile = new()
    {
        InvalidHttpsMessage = TokenUrlInvalidHttpsMessage,
        EmbeddedCredentialsMessage = TokenUrlEmbeddedCredentialsMessage,
        CredentialQueryMessage = TokenUrlCredentialQueryParameterMessage,
        DisallowedAddressMessage = TokenUrlDisallowedAddressMessage,
        DisallowedHostMessage = TokenUrlDisallowedHostMessage
    };

    private readonly record struct UrlValidationTarget(
        string Url,
        UrlValidationProfile Profile,
        IReadOnlyCollection<string>? AllowedHostSuffixes);

    public static Task<GeoservicesServiceUrlValidationResult> ValidateAsync(
        string serviceUrl,
        CancellationToken cancellationToken = default)
        => ValidateWithProfileAsync(
            new UrlValidationTarget(serviceUrl, ServiceUrlProfile, null),
            ResolveHostAddressesAsync,
            cancellationToken);

    public static Task<GeoservicesServiceUrlValidationResult> ValidateAsync(
        string serviceUrl,
        IReadOnlyCollection<string>? allowedHostSuffixes,
        CancellationToken cancellationToken = default)
        => ValidateWithProfileAsync(
            new UrlValidationTarget(serviceUrl, ServiceUrlProfile, allowedHostSuffixes),
            ResolveHostAddressesAsync,
            cancellationToken);

    public static Task<GeoservicesServiceUrlValidationResult> ValidateTokenUrlAsync(
        string tokenUrl,
        IReadOnlyCollection<string>? allowedHostSuffixes,
        CancellationToken cancellationToken = default)
        => ValidateWithProfileAsync(
            new UrlValidationTarget(tokenUrl, TokenUrlProfile, allowedHostSuffixes),
            ResolveHostAddressesAsync,
            cancellationToken);

    internal static Task<GeoservicesServiceUrlValidationResult> ValidateAsync(
        string serviceUrl,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        CancellationToken cancellationToken = default)
        => ValidateWithProfileAsync(
            new UrlValidationTarget(serviceUrl, ServiceUrlProfile, null),
            hostAddressResolver,
            cancellationToken);

    internal static Task<GeoservicesServiceUrlValidationResult> ValidateAsync(
        string serviceUrl,
        IReadOnlyCollection<string>? allowedHostSuffixes,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver)
        => ValidateWithProfileAsync(
            new UrlValidationTarget(serviceUrl, ServiceUrlProfile, allowedHostSuffixes),
            hostAddressResolver,
            CancellationToken.None);

    private static async Task<GeoservicesServiceUrlValidationResult> ValidateWithProfileAsync(
        UrlValidationTarget target,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        CancellationToken cancellationToken)
    {
        var profile = target.Profile;
        if (!Uri.TryCreate(target.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return GeoservicesServiceUrlValidationResult.Failure(profile.InvalidHttpsMessage);
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            return GeoservicesServiceUrlValidationResult.Failure(profile.EmbeddedCredentialsMessage);
        }

        if (HasCredentialQueryParameter(uri))
        {
            return GeoservicesServiceUrlValidationResult.Failure(profile.CredentialQueryMessage);
        }

        if (profile.PathValidator?.Invoke(uri) is { } pathError)
        {
            return GeoservicesServiceUrlValidationResult.Failure(pathError);
        }

        if (await NetworkAddressValidator.IsDisallowedAddressAsync(uri, hostAddressResolver, cancellationToken).ConfigureAwait(false))
        {
            return GeoservicesServiceUrlValidationResult.Failure(profile.DisallowedAddressMessage);
        }

        // PA-153: optional per-deployment host allowlist. When configured, only URLs whose host
        // exactly matches a listed suffix, or is below it on a DNS label boundary, are accepted.
        // This prevents credentialed SSRF to arbitrary public internet hosts if admin credentials are compromised.
        if (target.AllowedHostSuffixes is not null && !IsHostAllowed(uri.Host, target.AllowedHostSuffixes))
        {
            return GeoservicesServiceUrlValidationResult.Failure(profile.DisallowedHostMessage);
        }

        return GeoservicesServiceUrlValidationResult.Success();
    }

    internal static bool IsHostAllowed(string host, IReadOnlyCollection<string> allowedSuffixes)
    {
        if (string.IsNullOrWhiteSpace(host) || allowedSuffixes.Count == 0)
        {
            return false;
        }

        var normalizedHost = NormalizeHostAllowlistToken(host);
        if (normalizedHost.Length == 0)
        {
            return false;
        }

        return allowedSuffixes
            .Select(NormalizeHostAllowlistToken)
            .Where(normalizedSuffix => normalizedSuffix.Length > 0)
            .Any(normalizedSuffix =>
                normalizedHost == normalizedSuffix ||
                normalizedHost.EndsWith("." + normalizedSuffix, StringComparison.Ordinal));
    }

    private static string NormalizeHostAllowlistToken(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().Trim('.').ToLowerInvariant();

    private static bool IsServiceRootUrl(Uri uri)
    {
        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
        {
            return false;
        }

        var lastSegment = segments[^1];
        return lastSegment.Equals("FeatureServer", StringComparison.OrdinalIgnoreCase)
               || lastSegment.Equals("MapServer", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCredentialQueryParameter(Uri uri)
    {
        var query = uri.Query;
        if (query.Length <= 1)
        {
            return false;
        }

        foreach (var pair in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equalsIndex = pair.IndexOf('=', StringComparison.Ordinal);
            var name = equalsIndex >= 0 ? pair[..equalsIndex] : pair;
            var decodedName = DecodeQueryName(name);
            if (IsCredentialQueryName(decodedName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCredentialQueryName(string name)
        => name.Equals("token", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("access_token", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("accessToken", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("password", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("pass", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("pwd", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("apiKey", StringComparison.OrdinalIgnoreCase);

    private static string DecodeQueryName(string name)
    {
        try
        {
            return Uri.UnescapeDataString(name.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return name;
        }
    }

    private static Task<IPAddress[]> ResolveHostAddressesAsync(string host, CancellationToken cancellationToken)
        => Dns.GetHostAddressesAsync(host, cancellationToken);

}
