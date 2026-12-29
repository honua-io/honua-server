// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Infrastructure.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

internal sealed record GrpcTargetCandidate
{
    public string? RawUri { get; init; }

    public string? RawProfile { get; init; }

    public bool? ExplicitTls { get; init; }
}

internal sealed record ResolvedGrpcTileTarget
{
    public required string TargetUri { get; init; }

    public required string Authority { get; init; }

    public required Proto.SceneGrpcTransportProfile TransportProfile { get; init; }

    public required bool TlsRequired { get; init; }

    public required string MediaType { get; init; }

    public required string EndpointSuffix { get; init; }
}

internal static class SceneGrpcTargetResolver
{
    internal const string TileServiceName = "geospatial.v1.TileService";
    internal const string GetTileFullMethodName = "geospatial.v1.TileService/GetTile";
    internal const string StreamTilesFullMethodName = "geospatial.v1.TileService/StreamTiles";
    internal const string GrpcProfileWireValue = "grpc";
    internal const string GrpcWebProfileWireValue = "grpc-web";
    internal const string GrpcMediaType = "application/grpc";
    internal const string GrpcWebMediaType = "application/grpc-web";

    private const string PublicBaseUrlConfigKey = "Public:BaseUrl";
    private const string PublicBaseUrlEnvKey = "PUBLIC_BASE_URL";
    private const string TargetUriConfigKey = "Public:Grpc:TargetUri";
    private const string TargetUriEnvKey = "PUBLIC_GRPC_TARGET_URI";
    private const string TransportProfileConfigKey = "Public:Grpc:TransportProfile";
    private const string TransportProfileEnvKey = "PUBLIC_GRPC_TRANSPORT_PROFILE";
    private const string TlsRequiredConfigKey = "Public:Grpc:TlsRequired";
    private const string WebTargetUriConfigKey = "Public:Grpc:WebTargetUri";
    private const string WebTargetUriEnvKey = "PUBLIC_GRPC_WEB_TARGET_URI";
    private const string WebTlsRequiredConfigKey = "Public:Grpc:WebTlsRequired";

    public static IReadOnlyList<ResolvedGrpcTileTarget> ResolveTargets(IConfiguration? configuration)
    {
        var results = new List<ResolvedGrpcTileTarget>(2);
        var seen = new HashSet<(Proto.SceneGrpcTransportProfile, string)>();

        var primaryCandidate = new GrpcTargetCandidate
        {
            RawUri = GetFirstNonEmpty(configuration?[TargetUriConfigKey], configuration?[TargetUriEnvKey], Environment.GetEnvironmentVariable(TargetUriEnvKey)),
            RawProfile = GetFirstNonEmpty(configuration?[TransportProfileConfigKey], configuration?[TransportProfileEnvKey], Environment.GetEnvironmentVariable(TransportProfileEnvKey))
                ?? GrpcProfileWireValue,
            ExplicitTls = ReadOptionalBool(configuration, TlsRequiredConfigKey),
        };

        AppendIfValid(primaryCandidate, seen, results);

        var webCandidate = new GrpcTargetCandidate
        {
            RawUri = GetFirstNonEmpty(configuration?[WebTargetUriConfigKey], configuration?[WebTargetUriEnvKey], Environment.GetEnvironmentVariable(WebTargetUriEnvKey)),
            RawProfile = GrpcWebProfileWireValue,
            ExplicitTls = ReadOptionalBool(configuration, WebTlsRequiredConfigKey),
        };

        AppendIfValid(webCandidate, seen, results);
        return results;
    }

    public static ResolvedGrpcTileTarget? ResolveTargetOrNull(GrpcTargetCandidate candidate)
    {
        if (ParseTransportProfile(candidate.RawProfile) is not { } profileSpec)
        {
            return null;
        }

        if (ParseCredentialFreeHttpUri(candidate.RawUri) is not { } uri)
        {
            return null;
        }

        if (!IsSchemePortAndTlsConsistent(uri, candidate)
            || !ScenePublicHostValidator.IsPublicHost(uri.Host))
        {
            return null;
        }

        var normalizedPath = NormalizeTargetPath(uri.AbsolutePath, profileSpec.Profile);
        if (normalizedPath is null)
        {
            return null;
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var normalizedHost = uri.Host.ToLowerInvariant();
        var authority = string.Create(CultureInfo.InvariantCulture, $"{normalizedHost}:{uri.Port}");
        var normalizedUri = string.Create(CultureInfo.InvariantCulture, $"{uri.Scheme.ToLowerInvariant()}://{authority}{normalizedPath}");

        return new ResolvedGrpcTileTarget
        {
            TargetUri = normalizedUri,
            Authority = authority,
            TransportProfile = profileSpec.Profile,
            TlsRequired = isHttps,
            MediaType = profileSpec.MediaType,
            EndpointSuffix = profileSpec.Suffix,
        };
    }

    public static bool HasExplicitPublicBaseUrl(IConfiguration? configuration)
    {
        var configuredRaw = GetFirstNonEmpty(
            configuration?[PublicBaseUrlConfigKey],
            configuration?[PublicBaseUrlEnvKey],
            Environment.GetEnvironmentVariable(PublicBaseUrlEnvKey));
        return NormalizeCredentialFreeHttpBaseUrl(configuredRaw) is not null;
    }

    public static string? ResolveSafeHttpBaseUrl(HttpContext? httpContext, IConfiguration? configuration)
    {
        var configuredRaw = GetFirstNonEmpty(
            configuration?[PublicBaseUrlConfigKey],
            configuration?[PublicBaseUrlEnvKey],
            Environment.GetEnvironmentVariable(PublicBaseUrlEnvKey));

        if (!string.IsNullOrWhiteSpace(configuredRaw))
        {
            return NormalizeCredentialFreeHttpBaseUrl(configuredRaw);
        }

        if (httpContext?.RequestServices?.GetService<IConfiguration>() is null)
        {
            return null;
        }

        return NormalizeCredentialFreeHttpBaseUrl(BaseUrlResolver.GetBaseUrl(httpContext));
    }

    public static string? NormalizeCredentialFreeHttpBaseUrl(string? rawBaseUrl)
    {
        if (ParseCredentialFreeHttpUri(rawBaseUrl) is not { } uri)
        {
            return null;
        }

        var normalized = uri.AbsoluteUri.TrimEnd('/');
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static void AppendIfValid(
        GrpcTargetCandidate candidate,
        HashSet<(Proto.SceneGrpcTransportProfile, string)> seen,
        List<ResolvedGrpcTileTarget> results)
    {
        if (ResolveTargetOrNull(candidate) is { } resolved
            && seen.Add((resolved.TransportProfile, resolved.Authority)))
        {
            results.Add(resolved);
        }
    }

    private static Uri? ParseCredentialFreeHttpUri(string? rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return null;
        }

        var trimmed = rawUri.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            return null;
        }

        var isHttp = string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        var isHttps = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if ((!isHttp && !isHttps)
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || HasAtSignInAuthority(trimmed)
            || !string.IsNullOrEmpty(parsed.Query)
            || !string.IsNullOrEmpty(parsed.Fragment)
            || string.IsNullOrWhiteSpace(parsed.Host)
            || parsed.Port <= 0
            || parsed.Port > 65535)
        {
            return null;
        }

        return parsed;
    }

    private static bool HasAtSignInAuthority(string absoluteUri)
    {
        var schemeSep = absoluteUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep < 0)
        {
            return true;
        }

        var authorityStart = schemeSep + 3;
        var authorityEnd = absoluteUri.IndexOfAny(['/', '?', '#'], authorityStart);
        var authoritySpan = authorityEnd < 0
            ? absoluteUri.AsSpan(authorityStart)
            : absoluteUri.AsSpan(authorityStart, authorityEnd - authorityStart);
        return authoritySpan.Contains('@');
    }

    private readonly record struct TransportProfileSpec(
        Proto.SceneGrpcTransportProfile Profile,
        string MediaType,
        string Suffix);

    private static TransportProfileSpec? ParseTransportProfile(string? rawProfile)
    {
        if (string.Equals(rawProfile?.Trim(), GrpcProfileWireValue, StringComparison.OrdinalIgnoreCase))
        {
            return new TransportProfileSpec(Proto.SceneGrpcTransportProfile.Grpc, GrpcMediaType, GrpcProfileWireValue);
        }

        if (string.Equals(rawProfile?.Trim(), GrpcWebProfileWireValue, StringComparison.OrdinalIgnoreCase))
        {
            return new TransportProfileSpec(Proto.SceneGrpcTransportProfile.GrpcWeb, GrpcWebMediaType, GrpcWebProfileWireValue);
        }

        return null;
    }

    private static bool IsSchemePortAndTlsConsistent(Uri uri, GrpcTargetCandidate candidate)
    {
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        if (candidate.ExplicitTls.HasValue && candidate.ExplicitTls.Value != isHttps)
        {
            return false;
        }

        if ((isHttps && uri.Port == 80) || (!isHttps && uri.Port == 443))
        {
            return false;
        }

        return true;
    }

    private static string? NormalizeTargetPath(string absolutePath, Proto.SceneGrpcTransportProfile profile)
    {
        if (string.IsNullOrEmpty(absolutePath) || string.Equals(absolutePath, "/", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (profile == Proto.SceneGrpcTransportProfile.Grpc
            || absolutePath.Contains("..", StringComparison.Ordinal)
            || absolutePath.Contains('\\'))
        {
            return null;
        }

        return absolutePath.TrimEnd('/');
    }

    private static bool? ReadOptionalBool(IConfiguration? configuration, string key)
        => configuration is null ? null : configuration.GetValue<bool?>(key);

    private static string? GetFirstNonEmpty(string? first, string? second, string? third)
    {
        if (!string.IsNullOrWhiteSpace(first))
        {
            return first;
        }

        if (!string.IsNullOrWhiteSpace(second))
        {
            return second;
        }

        return !string.IsNullOrWhiteSpace(third) ? third : null;
    }
}
