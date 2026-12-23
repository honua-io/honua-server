// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;

namespace Honua.Core.Features.Migration.Services;

internal static class OgcApiFeaturesSourceScope
{
    private const string SourcePrefix = "s=";

    internal static string ComputeSourceKey(Uri serviceUri, string collectionId)
    {
        ArgumentNullException.ThrowIfNull(serviceUri);
        var builder = new UriBuilder(serviceUri)
        {
            Scheme = serviceUri.Scheme.ToLowerInvariant(),
            Host = serviceUri.Host.ToLowerInvariant(),
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
            Path = serviceUri.AbsolutePath.TrimEnd('/')
        };
        var canonical = string.Concat(builder.Uri.AbsoluteUri, "\n", collectionId.Trim());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static string Encode(string sourceKey, string filterScope)
        => string.Concat(SourcePrefix, sourceKey, "|", filterScope);

    internal static bool TryParse(string? storedScope, out string sourceKey, out string filterScope)
    {
        if (!string.IsNullOrEmpty(storedScope)
            && storedScope.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            var separator = storedScope.IndexOf('|', SourcePrefix.Length);
            if (separator > SourcePrefix.Length)
            {
                sourceKey = storedScope[SourcePrefix.Length..separator];
                filterScope = storedScope[(separator + 1)..];
                return true;
            }
        }

        sourceKey = string.Empty;
        filterScope = storedScope ?? string.Empty;
        return false;
    }
}
