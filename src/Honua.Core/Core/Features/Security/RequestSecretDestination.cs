// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;

namespace Honua.Core.Features.Security;

public static class RequestSecretDestination
{
    public static bool TryParseOrigin([NotNullWhen(true)] string? value, [NotNullWhen(true)] out Uri? origin)
    {
        origin = null;
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            parsed.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(parsed.Query) ||
            !string.IsNullOrEmpty(parsed.Fragment))
        {
            return false;
        }

        origin = OriginOf(parsed);
        return true;
    }

    public static Uri OriginOf(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri
            ? new Uri(uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), UriKind.Absolute)
            : throw new ArgumentException("A secret destination must be an absolute URI.", nameof(uri));
    }

    public static bool IsAmong(IReadOnlyList<Uri> origins, Uri? requestUri)
    {
        ArgumentNullException.ThrowIfNull(origins);
        return requestUri is { IsAbsoluteUri: true }
            && origins.Any(origin => Uri.Compare(
                origin, requestUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0);
    }
}
