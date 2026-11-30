// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using Honua.Core.Features.Infrastructure.Validation;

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
        if (address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
        {
            return false;
        }

        // Scene public endpoints reject all IPv6 transition/embedded-IPv4 encodings regardless of embedded IPv4.
        if (OutboundHttpUrlValidator.GetEmbeddedIpv4OrNull(address) is not null)
        {
            return false;
        }

        return !OutboundHttpUrlValidator.IsPrivateOrReservedAddress(address);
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
