// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;

namespace Honua.Core.Features.Infrastructure.Validation;

public enum OutboundHttpUrlFailureReason
{
    // An unclassified failure is permanent and is never reported as retryable.
    None = 0,

    InvalidUrl,

    EmbeddedCredentials,

    // A private or reserved address is a permanent failure; retrying cannot help.
    DisallowedAddress,

    HostResolutionUnavailable
}

public readonly record struct OutboundHttpUrlValidationResult(bool IsValid, Uri? Uri, string? ErrorMessage)
{
    // The classification stays off the positional constructor because this package is published and a new positional member would break existing binaries.
    public OutboundHttpUrlFailureReason FailureReason { get; init; }

    // A resolution failure still blocks the destination, and the failure is indeterminate rather than permanent.
    public bool IsHostResolutionUnavailable
        => FailureReason == OutboundHttpUrlFailureReason.HostResolutionUnavailable;

    public static OutboundHttpUrlValidationResult Success(Uri uri) => new(true, uri, null);

    public static OutboundHttpUrlValidationResult Failure(string message) => new(false, null, message);

    public static OutboundHttpUrlValidationResult Failure(string message, OutboundHttpUrlFailureReason reason)
        => new(false, null, message) { FailureReason = reason };
}

public static class OutboundHttpUrlValidator
{
    private const string InvalidHttpsUrlMessage = "must be a valid HTTPS URL.";
    private const string EmbeddedCredentialsMessage = "must not include embedded credentials.";
    private const string DisallowedAddressMessage =
        "resolves to a private, loopback, or unresolvable network address, which is not allowed.";
    private const string HostResolutionUnavailableMessage =
        "could not be verified because host name resolution is currently unavailable; the destination was not contacted.";

    private enum HostVettingOutcome
    {
        Allowed,
        Disallowed,
        ResolutionUnavailable
    }

    public static Task<OutboundHttpUrlValidationResult> ValidateAsync(
        string url,
        CancellationToken cancellationToken = default)
        => ValidateAsync(url, allowPrivateNetworks: false, cancellationToken);

    public static Task<OutboundHttpUrlValidationResult> ValidateAsync(
        string url,
        bool allowPrivateNetworks,
        CancellationToken cancellationToken = default)
        => ValidateAsync(url, ResolveHostAddressesAsync, allowPrivateNetworks, cancellationToken);

    public static OutboundHttpUrlValidationResult ValidateConfiguration(string url)
        => ValidateConfiguration(url, allowPrivateNetworks: false);

    public static OutboundHttpUrlValidationResult ValidateConfiguration(string url, bool allowPrivateNetworks)
        => ValidateConfiguration(url, ResolveHostAddresses, allowPrivateNetworks);

    public static Task<OutboundHttpUrlValidationResult> ValidateAsync(
        string url,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        CancellationToken cancellationToken = default)
        => ValidateAsync(url, hostAddressResolver, allowPrivateNetworks: false, cancellationToken);

    internal static async Task<OutboundHttpUrlValidationResult> ValidateAsync(
        string url,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        bool allowPrivateNetworks,
        CancellationToken cancellationToken)
    {
        if (!TryValidateBaseUri(url, allowPrivateNetworks, out var failure, out var uri))
        {
            return failure;
        }

        if (!allowPrivateNetworks)
        {
            var outcome = await VetHostAsync(uri, hostAddressResolver, cancellationToken).ConfigureAwait(false);
            if (outcome != HostVettingOutcome.Allowed)
            {
                return CreateHostFailure(outcome);
            }
        }

        return OutboundHttpUrlValidationResult.Success(uri);
    }

    internal static OutboundHttpUrlValidationResult ValidateConfiguration(
        string url,
        Func<string, IPAddress[]> hostAddressResolver)
        => ValidateConfiguration(url, hostAddressResolver, allowPrivateNetworks: false);

    internal static OutboundHttpUrlValidationResult ValidateConfiguration(
        string url,
        Func<string, IPAddress[]> hostAddressResolver,
        bool allowPrivateNetworks)
    {
        if (!TryValidateBaseUri(url, allowPrivateNetworks, out var failure, out var uri))
        {
            return failure;
        }

        if (!allowPrivateNetworks)
        {
            var outcome = VetHost(uri, hostAddressResolver);
            if (outcome != HostVettingOutcome.Allowed)
            {
                return CreateHostFailure(outcome);
            }
        }

        return OutboundHttpUrlValidationResult.Success(uri);
    }

    private static OutboundHttpUrlValidationResult CreateHostFailure(HostVettingOutcome outcome)
        => outcome == HostVettingOutcome.ResolutionUnavailable
            ? OutboundHttpUrlValidationResult.Failure(
                HostResolutionUnavailableMessage,
                OutboundHttpUrlFailureReason.HostResolutionUnavailable)
            : OutboundHttpUrlValidationResult.Failure(
                DisallowedAddressMessage,
                OutboundHttpUrlFailureReason.DisallowedAddress);

    private static bool TryValidateBaseUri(
        string url,
        bool allowPrivateNetworks,
        out OutboundHttpUrlValidationResult failure,
        out Uri uri)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out uri!) ||
            !IsAllowedScheme(uri, allowPrivateNetworks))
        {
            failure = OutboundHttpUrlValidationResult.Failure(
                InvalidHttpsUrlMessage,
                OutboundHttpUrlFailureReason.InvalidUrl);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(uri.UserInfo))
        {
            failure = OutboundHttpUrlValidationResult.Failure(
                EmbeddedCredentialsMessage,
                OutboundHttpUrlFailureReason.EmbeddedCredentials);
            return false;
        }

        // Loopback/localhost is only rejected under the default (strict) posture. The private-network
        // opt-in deliberately permits it for trusted operator-configured destinations.
        if (!allowPrivateNetworks && (uri.IsLoopback || IsLocalhostHostName(uri.Host)))
        {
            failure = OutboundHttpUrlValidationResult.Failure(
                DisallowedAddressMessage,
                OutboundHttpUrlFailureReason.DisallowedAddress);
            return false;
        }

        failure = default;
        return true;
    }

    private static bool IsAllowedScheme(Uri uri, bool allowPrivateNetworks)
        => uri.Scheme == Uri.UriSchemeHttps ||
           (allowPrivateNetworks && uri.Scheme == Uri.UriSchemeHttp);

    private static Task<IPAddress[]> ResolveHostAddressesAsync(string host, CancellationToken cancellationToken)
        => Dns.GetHostAddressesAsync(host, cancellationToken);

    private static IPAddress[] ResolveHostAddresses(string host)
        => Dns.GetHostAddresses(host);

    // Anything other than a conclusively public address blocks the destination; a resolver failure is indeterminate, and a malformed host name is permanent.
    private static async Task<HostVettingOutcome> VetHostAsync(
        Uri uri,
        Func<string, CancellationToken, Task<IPAddress[]>> hostAddressResolver,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(uri.Host, out var literalAddress))
        {
            return ToOutcome(IsPrivateOrReservedAddress(literalAddress));
        }

        IPAddress[] addresses;
        try
        {
            addresses = await hostAddressResolver(uri.DnsSafeHost, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return HostVettingOutcome.ResolutionUnavailable;
        }
        catch (ArgumentException)
        {
            return HostVettingOutcome.Disallowed;
        }

        return ToOutcome(ContainsPrivateOrReservedAddress(addresses));
    }

    private static HostVettingOutcome VetHost(
        Uri uri,
        Func<string, IPAddress[]> hostAddressResolver)
    {
        if (IPAddress.TryParse(uri.Host, out var literalAddress))
        {
            return ToOutcome(IsPrivateOrReservedAddress(literalAddress));
        }

        IPAddress[] addresses;
        try
        {
            addresses = hostAddressResolver(uri.DnsSafeHost);
        }
        catch (SocketException)
        {
            return HostVettingOutcome.ResolutionUnavailable;
        }
        catch (ArgumentException)
        {
            return HostVettingOutcome.Disallowed;
        }

        return ToOutcome(ContainsPrivateOrReservedAddress(addresses));
    }

    private static HostVettingOutcome ToOutcome(bool isPrivateOrReserved)
        => isPrivateOrReserved ? HostVettingOutcome.Disallowed : HostVettingOutcome.Allowed;

    // An empty address list is a conclusive denial, not an unavailable resolver that a caller could retry.
    private static bool ContainsPrivateOrReservedAddress(IPAddress[] addresses)
        => addresses.Length == 0 || addresses.Any(IsPrivateOrReservedAddress);

    public static bool IsLocalhostHostName(string host)
    {
        var normalized = host.TrimEnd('.');
        return string.Equals(normalized, "localhost", StringComparison.OrdinalIgnoreCase)
               || normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPrivateOrReservedAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> v4 = stackalloc byte[4];
            return !address.TryWriteBytes(v4, out _) || IsPrivateOrReservedIpv4(v4);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> v6 = stackalloc byte[16];
            if (!address.TryWriteBytes(v6, out _) || IsReservedIpv6Prefix(address, v6))
            {
                return true;
            }

            return GetEmbeddedIpv4OrNull(address) is { } embedded && IsPrivateOrReservedAddress(embedded);
        }

        return false;
    }

    public static IPAddress? GetEmbeddedIpv4OrNull(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out _))
        {
            return null;
        }

        if (bytes[..8].IndexOfAnyExcept((byte)0) < 0 &&
            ((bytes[8] == 0 && bytes[9] == 0 && bytes[10] == 0 && bytes[11] == 0) ||
             (bytes[8] == 0xff && bytes[9] == 0xff && bytes[10] == 0 && bytes[11] == 0)))
        {
            return new IPAddress(bytes[12..16]);
        }

        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return new IPAddress(bytes[2..6]);
        }

        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b &&
            bytes[4..12].IndexOfAnyExcept((byte)0) < 0)
        {
            return new IPAddress(bytes[12..16]);
        }

        return null;
    }

    private static bool IsPrivateOrReservedIpv4(ReadOnlySpan<byte> b)
        => b[0] is 0 or 10 or 127 || b[0] >= 224 ||
           (b[0] == 100 && b[1] is >= 64 and <= 127) ||
           (b[0] == 169 && b[1] == 254) ||
           (b[0] == 172 && b[1] is >= 16 and <= 31) ||
           (b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99))) ||
           (b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100))) ||
           (b[0] == 203 && b[1] == 0 && b[2] == 113);

    private static bool IsReservedIpv6Prefix(IPAddress address, ReadOnlySpan<byte> b)
        => address.Equals(IPAddress.IPv6None) ||
           address.Equals(IPAddress.IPv6Loopback) ||
           b[0] == 0xff ||
           (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) ||
           (b[0] == 0xfe && (b[1] & 0xc0) == 0xc0) ||
           (b[0] & 0xfe) == 0xfc ||
           (b[0] == 0x01 && b[1] == 0x00 && b[2..8].IndexOfAnyExcept((byte)0) < 0) ||
           (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01) ||
           (b[0] == 0x20 && b[1] == 0x01 && ((b[2] & 0xfe) == 0x00 || (b[2] == 0x0d && b[3] == 0xb8)));
}
