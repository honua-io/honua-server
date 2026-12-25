// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text;

namespace Honua.Core.Features.Migration.Services;

internal static class BasicAuthenticationHeader
{
    // UTF-8 keeps every character of a name or password; ASCII would send a question mark for the others.
    public static AuthenticationHeaderValue Create(string? username, string? password)
        => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
}
