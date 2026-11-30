// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;

namespace Honua.Scene.Grpc;

internal static class ScenePublicHostValidator
{
    private static readonly string[] InternalHostSuffixes =
    [
        ".localhost",
        ".local",
        ".internal",
        ".localdomain",
        ".lan",
        ".home.arpa",
        ".cluster.local",
        ".svc",
        ".intranet",
        ".corp",
    ];

    public static bool IsPublicHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var unbracketed = host.Length >= 2 && host[0] == '[' && host[^1] == ']'
            ? host[1..^1]
            : host;

        return IPAddress.TryParse(unbracketed, out var address)
            ? IsPublicIpAddress(address)
            : IsPublicDnsHost(unbracketed);
    }

    private static bool IsPublicIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicIpv4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicIpv6(address),
            _ => false,
        };
    }

    private static bool IsPublicIpv4(byte[] bytes)
    {
        if (bytes.Length != 4)
        {
            return false;
        }

        var b0 = bytes[0];
        var b1 = bytes[1];
        if (b0 is 0 or 10 or 127 || b0 >= 224)
        {
            return false;
        }

        if ((b0 == 100 && b1 is >= 64 and <= 127)
            || (b0 == 169 && b1 == 254)
            || (b0 == 172 && b1 is >= 16 and <= 31)
            || (b0 == 192 && (b1 == 168 || (b1 == 0 && bytes[2] == 0)))
            || (b0 == 198 && b1 is 18 or 19))
        {
            return false;
        }

        return true;
    }

    private static bool IsPublicIpv6(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6Any)
            || IPAddress.IsLoopback(address)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 16 && (bytes[0] & 0xFE) != 0xFC;
    }

    private static bool IsPublicDnsHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized)
            || normalized.Contains("..", StringComparison.Ordinal)
            || !normalized.Contains('.')
            || string.Equals(normalized, "localhost", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var suffix in InternalHostSuffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
