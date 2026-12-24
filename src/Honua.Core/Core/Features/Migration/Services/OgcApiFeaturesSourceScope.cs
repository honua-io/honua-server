// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;

namespace Honua.Core.Features.Migration.Services;

internal static class OgcApiFeaturesSourceScope
{
    private const string SourcePrefix = "s=";

    internal static string ComputeSourceKey(Uri serviceUri, string collectionId, string identifyingQuery = "")
    {
        ArgumentNullException.ThrowIfNull(serviceUri);
        var builder = new UriBuilder(serviceUri)
        {
            Scheme = serviceUri.Scheme.ToLowerInvariant(),
            Host = serviceUri.Host.ToLowerInvariant(),
            UserName = string.Empty,
            Password = string.Empty,
            Query = identifyingQuery,
            Fragment = string.Empty,
            Path = serviceUri.AbsolutePath.TrimEnd('/')
        };
        var canonical = string.Concat(builder.Uri.AbsoluteUri, "\n", collectionId.Trim());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static string Encode(string sourceKey, string filterScope)
        => string.Concat(SourcePrefix, sourceKey, "|", filterScope);

    internal readonly record struct ParsedScope(string? SourceKey, string FilterScope);

    internal static ParsedScope Parse(string? storedScope)
    {
        if (!string.IsNullOrEmpty(storedScope)
            && storedScope.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            var separator = storedScope.IndexOf('|', SourcePrefix.Length);
            if (separator > SourcePrefix.Length)
            {
                return new ParsedScope(storedScope[SourcePrefix.Length..separator], storedScope[(separator + 1)..]);
            }
        }

        return new ParsedScope(null, storedScope ?? string.Empty);
    }
}
