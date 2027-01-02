// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;

namespace Honua.TestKit.Infrastructure;

public static class GeoServicesErrorEnvelope
{
    public static bool IsPresent(string responseContent) =>
        TryReadError(responseContent, static error => error.ValueKind != JsonValueKind.Null);

    public static int? ReadCode(string responseContent) =>
        TryReadError(responseContent, static error =>
            error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("code", out var codeProperty)
            && codeProperty.ValueKind == JsonValueKind.Number
            && codeProperty.TryGetInt32(out var code)
                ? code
                : (int?)null);

    public static bool IsServerError(HttpStatusCode statusCode, string responseContent) =>
        (int)statusCode >= 500 || ReadCode(responseContent) >= 500;

    private static TResult? TryReadError<TResult>(string responseContent, Func<JsonElement, TResult> read)
    {
        if (responseContent.AsSpan().TrimStart() is not ['{', ..])
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(responseContent);
            return document.RootElement.TryGetProperty("error", out var error) ? read(error) : default;
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
