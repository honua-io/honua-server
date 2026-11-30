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
            return false;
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
        var b2 = bytes[2];
        if (b0 is 0 or 10 or 127 || b0 >= 224)
        {
            return false;
        }

        if ((b0 == 100 && b1 is >= 64 and <= 127)
            || (b0 == 169 && b1 == 254)
            || (b0 == 172 && b1 is >= 16 and <= 31)
            || (b0 == 192 && (b1 == 168 || (b1 == 0 && b2 is 0 or 2) || (b1 == 88 && b2 == 99)))
            || (b0 == 198 && (b1 is 18 or 19 || (b1 == 51 && b2 == 100)))
            || (b0 == 203 && b1 == 0 && b2 == 113))
        {
            return false;
        }

        return true;
    }

    private static bool IsPublicIpv6(IPAddress address)
    {
        if (address.Equals(IPAddress.IPv6Any)
            || IPAddress.IsLoopback(address)
            || address.IsIPv4MappedToIPv6
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast
            || address.IsIPv6UniqueLocal)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[16];
        return address.TryWriteBytes(bytes, out _) && !IsReservedIpv6Prefix(bytes);
    }

    private static bool IsReservedIpv6Prefix(ReadOnlySpan<byte> b)
    {
        if (IsAllZero(b[..12]))
        {
            return true;
        }

        if ((IsAllZero(b[..10]) && b[10] == 0xff && b[11] == 0xff)
            || (IsAllZero(b[..8]) && b[8] == 0xff && b[9] == 0xff && b[10] == 0x00 && b[11] == 0x00))
        {
            return true;
        }

        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b
            && (IsAllZero(b[4..12]) || (b[4] == 0x00 && b[5] == 0x01)))
        {
            return true;
        }

        if (b[0] == 0x01 && b[1] == 0x00 && IsAllZero(b[2..8]))
        {
            return true;
        }

        return (b[0] == 0x20 && b[1] == 0x01 && ((b[2] & 0xfe) == 0x00 || (b[2] == 0x0d && b[3] == 0xb8)))
            || (b[0] == 0x20 && b[1] == 0x02)
            || (b[0] & 0xfe) == 0xfc;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
        => bytes.IndexOfAnyExcept((byte)0) < 0;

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
