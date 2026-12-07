// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Infrastructure.Validation;
using Microsoft.Extensions.Hosting;

namespace Honua.Infrastructure.Authentication;

internal sealed class OidcBackchannelHandlerOptions
{
    public IHostEnvironment? Environment { get; init; }

    public required Func<OidcAuthenticationOptions?> GetOidcOptions { get; init; }

    public IOidcRuntimeProviderSource? RuntimeProviders { get; init; }

    public Func<string, CancellationToken, Task<IPAddress[]>>? HostAddressResolver { get; init; }
}

// Backchannel OIDC requests (discovery, JWKS, token exchange) never follow redirects or store cookies,
// and in production pin DNS at connect time to refuse loopback, RFC1918, and cloud metadata addresses
// unless the operator explicitly opts in for configured private-network authorities.
internal static class OidcBackchannelHttpHandler
{
    internal const int MaxMetadataDocumentBytes = 256 * 1024;
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int ReadChunkSize = 8192;

    private static readonly IPAddress AwsIpv6MetadataAddress = IPAddress.Parse("fd00:ec2::254");

    private static readonly PinnedDnsFailureMessages PinnedMessages = new(
        "The OIDC destination resolves to a private, loopback, or unresolvable network address, which is not allowed.",
        "Unable to connect to the OIDC destination.");

    private static readonly Lazy<HttpClient> SharedPublicClient = new(() => CreatePublicOnlyClient());
    private static readonly Lazy<HttpClient> SharedPrivateNetworkClient = new(CreateClientAllowingPrivateNetworks);

    internal static bool AllowsPrivateNetworks(IHostEnvironment? environment)
        => environment is not null && (environment.IsDevelopment() || environment.IsEnvironment("Test"));

    internal static HttpClient GetSharedClientForEnvironment(IHostEnvironment? environment)
        => AllowsPrivateNetworks(environment)
            ? SharedPrivateNetworkClient.Value
            : SharedPublicClient.Value;

    internal static HttpClient GetSharedPublicOnlyClient() => SharedPublicClient.Value;

    internal static HttpClient GetSharedClientAllowingPrivateNetworks() => SharedPrivateNetworkClient.Value;

    internal static SocketsHttpHandler CreateForEnvironment(IHostEnvironment? environment)
        => AllowsPrivateNetworks(environment)
            ? CreateAllowingPrivateNetworks()
            : CreatePublicOnly();

    internal static SocketsHttpHandler CreateForOidc(OidcBackchannelHandlerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (AllowsPrivateNetworks(options.Environment))
        {
            return CreateAllowingPrivateNetworks();
        }

        var resolver = options.HostAddressResolver ?? Dns.GetHostAddressesAsync;
        var connectState = new OidcConnectState(options, new PinnedDnsConnector(resolver, PinnedMessages), resolver);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            MaxConnectionsPerServer = 10,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = (context, cancellationToken) =>
                ConnectOidcAsync(context, connectState, cancellationToken),
        };
    }

    internal static HttpClient CreateClientForOidc(OidcBackchannelHandlerOptions options)
        => CreateWrappedClient(() => CreateForOidc(options));

    internal static bool IsSameAuthorityOrigin(Uri? requestUri, string? authority)
        => requestUri is not null
            && Uri.TryCreate(authority, UriKind.Absolute, out var authorityUri)
            && string.Equals(requestUri.Scheme, authorityUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(requestUri.Host, authorityUri.Host, StringComparison.OrdinalIgnoreCase)
            && requestUri.Port == authorityUri.Port;

    internal static bool IsPrivateNetworkAllowedForRequest(
        Uri? requestUri,
        OidcAuthenticationOptions? oidcOptions,
        IOidcRuntimeProviderSource? runtimeProviders = null)
    {
        if (requestUri is null || oidcOptions?.AllowPrivateNetworkAuthorities != true)
        {
            return false;
        }

        foreach (var provider in OidcProviderCatalog.GetProviders(oidcOptions, runtimeProviders))
        {
            if (provider.IsValid && IsSameAuthorityOrigin(requestUri, provider.Authority))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record OidcConnectState(
        OidcBackchannelHandlerOptions Options,
        PinnedDnsConnector Connector,
        Func<string, CancellationToken, Task<IPAddress[]>> Resolver);

    private static async ValueTask<Stream> ConnectOidcAsync(
        SocketsHttpConnectionContext context,
        OidcConnectState state,
        CancellationToken cancellationToken)
    {
        var requestUri = context.InitialRequestMessage.RequestUri;
        var host = context.DnsEndPoint.Host;
        var allowPrivate = IsPrivateNetworkAllowedForRequest(
            requestUri, state.Options.GetOidcOptions(), state.Options.RuntimeProviders);

        var addresses = allowPrivate
            ? await TryResolveOptedInPrivateAddressesAsync(host, state.Resolver, cancellationToken).ConfigureAwait(false)
            : await PinnedDnsConnector.TryResolveAllowedAddressesAsync(host, state.Resolver, cancellationToken).ConfigureAwait(false);
        if (addresses is null)
        {
            throw new HttpRequestException(PinnedMessages.DisallowedAddress);
        }

        return await state.Connector.ConnectToFirstReachableAsync(addresses, context.DnsEndPoint.Port, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IPAddress[]?> TryResolveOptedInPrivateAddressesAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literalAddress))
        {
            addresses = [literalAddress];
        }
        else
        {
            try
            {
                addresses = await resolver(host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
            {
                return null;
            }
        }

        if (addresses.Length == 0 || addresses.Any(IsAlwaysBlockedAddress))
        {
            return null;
        }

        return addresses;
    }

    // Even with private-network authorities opted in, link-local (including IPv4/IPv6 cloud IMDS)
    // and unspecified addresses remain blocked in Production.
    private static bool IsAlwaysBlockedAddress(IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (normalized.Equals(IPAddress.Any) || normalized.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (normalized.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = normalized.GetAddressBytes();
            return bytes[0] == 169 && bytes[1] == 254;
        }

        return normalized.IsIPv6LinkLocal || normalized.Equals(AwsIpv6MetadataAddress);
    }

    internal static SocketsHttpHandler CreateAllowingPrivateNetworks() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    internal static SocketsHttpHandler CreatePublicOnly(
        Func<string, CancellationToken, Task<IPAddress[]>>? hostAddressResolver = null)
    {
        var resolver = hostAddressResolver ?? Dns.GetHostAddressesAsync;
        var handler = new PinnedDnsConnector(resolver, PinnedMessages).CreateHandler(maxConnectionsPerServer: 10);
        handler.UseCookies = false;
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        handler.ConnectTimeout = TimeSpan.FromSeconds(10);
        return handler;
    }

    internal static HttpClient CreateClientAllowingPrivateNetworks()
        => CreateWrappedClient(CreateAllowingPrivateNetworks);

    internal static HttpClient CreatePublicOnlyClient(
        Func<string, CancellationToken, Task<IPAddress[]>>? hostAddressResolver = null)
        => CreateWrappedClient(() => CreatePublicOnly(hostAddressResolver));

    internal static async Task<byte[]> ReadBoundedBytesAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Headers.ContentLength is { } declaredLength && declaredLength > maxBytes)
        {
            throw new InvalidOperationException("OIDC response body exceeds the maximum allowed size.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(RequestTimeout);
        try
        {
            return await ReadStreamWithLimitAsync(content, maxBytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Timed out reading OIDC response body.", ex);
        }
    }

    private static async Task<byte[]> ReadStreamWithLimitAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(ReadChunkSize, maxBytes + 1)];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException("OIDC response body exceeds the maximum allowed size.");
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static HttpClient CreateWrappedClient(Func<SocketsHttpHandler> createHandler)
    {
        var handler = createHandler();
        HttpClient? client = null;
        try
        {
            client = new HttpClient(handler, disposeHandler: true);
            client.Timeout = RequestTimeout;
            return client;
        }
        catch
        {
            if (client is not null)
            {
                client.Dispose();
            }
            else
            {
                handler.Dispose();
            }

            throw;
        }
    }
}
