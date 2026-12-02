// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Helpers;

internal static class ReverseProxyHostClassifier
{
    internal static bool HeaderIndicatesHttps(StringValues values)
    {
        if (values.Count == 0)
        {
            return false;
        }

        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var firstHop = raw.Split(',')[0].Trim();
            if (string.Equals(firstHop, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HeaderHasExternalHost(StringValues values)
    {
        if (values.Count == 0)
        {
            return false;
        }

        foreach (var raw in values)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var firstHop = raw.Split(',')[0].Trim();
            var host = ExtractHostWithoutPort(firstHop);
            if (!string.IsNullOrWhiteSpace(host) && !IsInternalOrLocalHost(host))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool UsesHttpScheme(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

    internal static bool IsNonLoopbackHttpUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !IsLoopbackHost(uri.Host);

    internal static bool IsInternalOrLocalBaseUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsInternalOrLocalHost(uri.Host);

    internal static bool IsInternalOrLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return true;
        }

        var normalized = host.Trim().Trim('[', ']');
        if (IsLoopbackHost(normalized))
        {
            return true;
        }

        if (IPAddress.TryParse(normalized, out var address))
        {
            return IsPrivateOrLocalIp(address);
        }

        // Single-label container/pod hostnames and private DNS suffixes are internal origins.
        return !normalized.Contains('.', StringComparison.Ordinal)
            || normalized.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".cluster.local", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractHostWithoutPort(string authority)
        => Uri.TryCreate($"https://{authority}", UriKind.Absolute, out var uri)
            ? uri.Host
            : authority;

    private static bool IsLoopbackHost(string host)
        => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    private static bool IsPrivateOrLocalIp(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (bytes[0] & 0xFE) == 0xFC;
        }

        return false;
    }
}
