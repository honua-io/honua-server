// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Services;

// Recognizes query parameters that carry a credential, in the spellings that services and gateways use.
internal static class SourceCredentialParameters
{
    private static readonly string[] NameParts =
    [
        "token", "secret", "credential", "signature", "password", "passwd", "passphrase",
        "apikey", "authkey", "accesskey", "subscriptionkey"
    ];

    private static readonly HashSet<string> Names =
        new(StringComparer.Ordinal) { "auth", "authorization", "key", "pass", "pwd", "session", "sessionid", "sig" };

    public static bool IsCredential(string parameterName)
    {
        var name = parameterName
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        return Names.Contains(name) || NameParts.Any(part => name.Contains(part, StringComparison.Ordinal));
    }
}
