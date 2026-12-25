// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Logging;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Logging;

internal static class RequestLogDetails
{
    private const int MaxParameters = 32;
    private const int MaxParameterNameLength = 40;

    // The audit trail names the same caller; an API key appears as its stable id, never as the key.
    internal static string CallerId(HttpContext context)
        => LogValueRedactor.SanitizeForLog(AuditContextResolver.ResolveActor(context, out _));

    // A parameter without a value is left out: "?abc" or "?abc==" can be a bare credential instead of a name.
    internal static string QueryParameterNames(IQueryCollection query)
        => string.Join(',', query
            .Where(static parameter => HasValue(parameter.Value) && IsParameterName(parameter.Key))
            .Select(static parameter => parameter.Key)
            .Take(MaxParameters));

    private static bool HasValue(StringValues values)
        => values.Any(static value => !string.IsNullOrEmpty(value?.Trim('=')));

    private static bool IsParameterName(string text)
        => text.Length is > 0 and <= MaxParameterNameLength
            && (char.IsAsciiLetter(text[0]) || text[0] == '$')
            && text.All(static character => char.IsAsciiLetterOrDigit(character) || character is '$' or '_' or '-' or '.' or ':');
}
