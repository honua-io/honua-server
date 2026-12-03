// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Core.Features.Migration.Services;

internal readonly record struct MigrationServiceUrlPolicy(
    string HttpOrHttpsMessage,
    string HttpsOnlyMessage,
    string EmbeddedCredentialsMessage,
    string DisallowedAddressMessage,
    string ConnectionFailureMessage);

internal sealed record MigrationPinnedDnsClient(
    MigrationServiceUrlPolicy Policy,
    AsyncLocal<bool> UnsafeLocalUrlsAllowed,
    int MaxConnectionsPerServer);

internal static class MigrationPinnedDns
{
    internal static Func<string, CancellationToken, Task<IPAddress[]>> SystemHostAddressResolver
        => PinnedDnsConnector.SystemHostAddressResolver;

    internal static PinnedDnsHandlerOptions ToHandlerOptions(MigrationPinnedDnsClient client)
        => new()
        {
            Messages = new PinnedDnsFailureMessages(
                client.Policy.DisallowedAddressMessage,
                client.Policy.ConnectionFailureMessage),
            MaxConnectionsPerServer = client.MaxConnectionsPerServer,
            AllowUnsafeLocalUrls = () => client.UnsafeLocalUrlsAllowed.Value,
        };

    // Redirects are never followed and every connection re-resolves and re-checks the host,
    // so DNS cannot change between URL validation and the socket.
    // The unsafe-local switch is read for each connection, not when the shared handler is built.
    internal static SocketsHttpHandler CreateHandler(
        MigrationPinnedDnsClient client,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostAddressResolver)
        => PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            ToHandlerOptions(client) with { HostAddressResolver = hostAddressResolver });

    internal static Uri ValidateServiceUri(string serviceUrl, bool allowUnsafeLocalUrls, MigrationServiceUrlPolicy policy)
    {
        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) ||
            (allowUnsafeLocalUrls
                ? uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps
                : uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new HttpRequestException(allowUnsafeLocalUrls
                ? policy.HttpOrHttpsMessage
                : policy.HttpsOnlyMessage);
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            throw new HttpRequestException(policy.EmbeddedCredentialsMessage);
        }

        if (!allowUnsafeLocalUrls &&
            (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
        {
            throw new HttpRequestException(policy.DisallowedAddressMessage);
        }

        return uri;
    }

    internal static async Task<IPAddress[]> ResolveAllowedAddressesAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        bool allowUnsafeLocalUrls,
        MigrationServiceUrlPolicy policy,
        CancellationToken cancellationToken)
    {
        var addresses = allowUnsafeLocalUrls
            ? await PinnedDnsConnector.TryResolveAnyAddressesAsync(host, hostAddressResolver, cancellationToken).ConfigureAwait(false)
            : await PinnedDnsConnector.TryResolveAllowedAddressesAsync(host, hostAddressResolver, cancellationToken).ConfigureAwait(false);
        return addresses ?? throw new HttpRequestException(policy.DisallowedAddressMessage);
    }

    internal static Uri? ResolveRedirectUri(Uri requestUri, Uri? location)
    {
        if (location == null)
        {
            return null;
        }

        return location.IsAbsoluteUri
            ? location
            : Uri.TryCreate(requestUri, location, out var redirectUri)
                ? redirectUri
                : null;
    }

    internal static bool IsSafeRedirectUri(Uri requestUri, Uri redirectUri)
    {
        if (redirectUri.Scheme != Uri.UriSchemeHttp &&
            redirectUri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(redirectUri.UserInfo) ||
            !string.Equals(requestUri.DnsSafeHost, redirectUri.DnsSafeHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (requestUri.Scheme == Uri.UriSchemeHttps && redirectUri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        if (requestUri.Scheme == redirectUri.Scheme)
        {
            return requestUri.Port == redirectUri.Port;
        }

        return requestUri.Scheme == Uri.UriSchemeHttp &&
               redirectUri.Scheme == Uri.UriSchemeHttps &&
               IsDefaultPort(requestUri) &&
               IsDefaultPort(redirectUri);
    }

    private static bool IsDefaultPort(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            return uri.Port == 80;
        }

        return uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443;
    }
}
