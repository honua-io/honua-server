// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.OData.Services;

internal static class ODataProtocolHeaders
{
    internal const string CurrentVersion = "4.01";
    internal const string V4CompatibleVersion = "4.0";
    private static readonly Version CurrentParsedVersion = new(4, 1);
    internal const string ODataMaxVersionHeader = "OData-MaxVersion";
    internal const string ODataVersionHeader = "OData-Version";
    internal const string Ieee754CompatibleParameter = ";IEEE754Compatible=true";
    private const string VaryHeader = "Vary";

    public static void SetVersionHeader(HttpContext context)
    {
        context.Response.Headers[ODataVersionHeader] = GetResponseVersion(context);

        if (context.Request.Headers.ContainsKey(ODataMaxVersionHeader))
        {
            AppendVary(context.Response.Headers, ODataMaxVersionHeader);
        }
    }

    public static string GetResponseVersion(HttpContext context)
        => RequestCapsResponseAtODataV4(context.Request.Headers)
            ? V4CompatibleVersion
            : CurrentVersion;

    private static bool RequestCapsResponseAtODataV4(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(ODataMaxVersionHeader, out var values))
        {
            return false;
        }

        return values
            .Where(headerValue => headerValue is not null)
            .SelectMany(headerValue => headerValue!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Any(token => Version.TryParse(token, out var maxVersion) && maxVersion < CurrentParsedVersion);
    }

    // Protocol 8.1.5: a request without OData-Version uses its OData-MaxVersion, else the newest version served.
    public static bool IsPayloadBeforeV401(string? version, string? maxVersion)
        => Version.TryParse(string.IsNullOrWhiteSpace(version) ? maxVersion : version, out var payloadVersion)
            && payloadVersion < CurrentParsedVersion;

    // OData JSON 4.01 section 3.2: IEEE754Compatible=true serializes Edm.Int64, Edm.Decimal, and counts as strings.
    public static bool IsIeee754Compatible(HttpRequest request, string? format)
    {
        if (!string.IsNullOrWhiteSpace(format))
        {
            return IsIeee754CompatibleMediaType(format);
        }

        return IsIeee754CompatibleMediaType(request.Headers.Accept.ToString());
    }

    public static bool IsIeee754CompatibleMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return mediaType.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SelectMany(static part => part.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Any(static param =>
            {
                var eq = param.IndexOf('=', StringComparison.Ordinal);
                return eq > 0
                    && param[..eq].Trim().Equals("IEEE754Compatible", StringComparison.OrdinalIgnoreCase)
                    && param[(eq + 1)..].Trim().Trim('"').Equals("true", StringComparison.OrdinalIgnoreCase);
            });
    }

    private static void AppendVary(IHeaderDictionary headers, string value)
    {
        if (!headers.TryGetValue(VaryHeader, out var existing) || StringValues.IsNullOrEmpty(existing))
        {
            headers[VaryHeader] = value;
            return;
        }

        var alreadyPresent = existing.Any(headerValue =>
            headerValue != null &&
            headerValue.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Any(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase)));

        if (!alreadyPresent)
        {
            headers[VaryHeader] = StringValues.Concat(existing, value);
        }
    }
}
