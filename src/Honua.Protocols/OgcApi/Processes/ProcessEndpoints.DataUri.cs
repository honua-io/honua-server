// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Geoprocessing;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Processes.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Ogc.Api.Processes;

internal static partial class ProcessEndpoints
{
    internal static bool TryDecodeDataUri(
        string uri,
        long maxArtifactBytes,
        out byte[] payload,
        out string? mediaType,
        out string? error)
    {
        payload = [];
        mediaType = null;
        error = null;
        var separator = uri.IndexOf(',');
        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || separator < 5)
        {
            error = "the value is not a valid data URI.";
            return false;
        }

        var descriptor = uri[5..separator];
        var base64 = descriptor.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        var mediaTypeSeparator = descriptor.IndexOf(';');
        mediaType = mediaTypeSeparator >= 0 ? descriptor[..mediaTypeSeparator] : descriptor;
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            mediaType = "text/plain";
        }

        var encodedPayload = Uri.UnescapeDataString(uri[(separator + 1)..]);
        if (base64 && ExceedsBase64Limit(encodedPayload.Length, maxArtifactBytes))
        {
            error = "the referenced value exceeds the configured input limit.";
            return false;
        }

        try
        {
            payload = base64
                ? Convert.FromBase64String(encodedPayload)
                : System.Text.Encoding.UTF8.GetBytes(encodedPayload);
        }
        catch (Exception exception) when (exception is FormatException or UriFormatException)
        {
            error = "the data URI payload is malformed.";
            return false;
        }

        if (payload.LongLength > maxArtifactBytes)
        {
            payload = [];
            error = "the referenced value exceeds the configured input limit.";
            return false;
        }

        return true;
    }

    private static bool ExceedsBase64Limit(int encodedLength, long maxArtifactBytes)
    {
        if (maxArtifactBytes < 0)
        {
            return true;
        }

        const long maxExactBudget = (long.MaxValue / 4L) * 3L;
        if (maxArtifactBytes >= maxExactBudget)
        {
            return false;
        }

        return encodedLength > ((maxArtifactBytes + 2L) / 3L) * 4L;
    }

    private static async Task<byte[]?> ReadBoundedAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static bool IsJsonMediaType(string? mediaType)
    {
        var essence = GetMediaTypeEssence(mediaType);
        return !string.IsNullOrWhiteSpace(essence)
               && (essence.EndsWith("/json", StringComparison.OrdinalIgnoreCase)
                   || essence.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetMediaTypeEssence(string? mediaType)
        => mediaType?.Split(';', 2, StringSplitOptions.TrimEntries)[0];

    internal readonly record struct InputNormalizationResult(
        OgcExecuteRequest? Request, string? Error, AnalysisPlan? AuthorizedPlan = null);

    private readonly record struct ResolvedInputReference(JsonElement Value, string? MediaType, string? Error, long SizeBytes = 0);

    private static JsonElement GetInlineInputValue(JsonElement input, out string? mediaType)
    {
        mediaType = null;
        if (input.ValueKind != JsonValueKind.Object
            || (input.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            || !input.TryGetProperty("value", out var value))
        {
            return input;
        }

        if (input.TryGetProperty("mediaType", out var mediaTypeElement)
            && mediaTypeElement.ValueKind == JsonValueKind.String)
        {
            mediaType = mediaTypeElement.GetString();
        }
        else if (input.TryGetProperty("format", out var format)
                 && format.ValueKind == JsonValueKind.Object
                 && format.TryGetProperty("mediaType", out mediaTypeElement)
                 && mediaTypeElement.ValueKind == JsonValueKind.String)
        {
            mediaType = mediaTypeElement.GetString();
        }

        return value;
    }

    private static bool HasPreference(IEnumerable<string?> values, string preference)
        => values
            .SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(value => value.Split(';', 2, StringSplitOptions.TrimEntries)[0])
            .Any(value => string.Equals(value.Trim(), preference, StringComparison.OrdinalIgnoreCase));
}
