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
    internal static async Task<InputNormalizationResult> NormalizeInputReferencesAsync(
        OgcExecuteRequest request,
        ProcessDefinition definition,
        IHttpClientFactory httpClientFactory,
        long maxArtifactBytes,
        Func<AnalysisPlan, Task<AnalysisPlan>> authorizeReferencesAsync,
        CancellationToken cancellationToken)
    {
        if (request.Inputs == null)
        {
            return new InputNormalizationResult(request, null);
        }

        var parameters = definition.Parameters.ToDictionary(parameter => parameter.Name, StringComparer.Ordinal);
        foreach (var inputName in request.Inputs.Keys.Where(inputName => !parameters.ContainsKey(inputName)))
        {
            return new InputNormalizationResult(null, $"Unknown input '{inputName}' for process '{definition.ProcessId}'.");
        }

        foreach (var input in request.Inputs)
        {
            if (input.Value.ValueKind == JsonValueKind.Object
                && input.Value.TryGetProperty("href", out var reference)
                && (reference.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(reference.GetString())))
            {
                return new InputNormalizationResult(null, $"Input '{input.Key}' href must be a non-empty string.");
            }

            if (parameters[input.Key].AcceptsGeoJsonDataUri
                && TryGetReferenceHref(input.Value, out _)
                && input.Value.TryGetProperty("type", out var referenceType)
                && (referenceType.ValueKind != JsonValueKind.String || !IsJsonMediaType(referenceType.GetString())))
            {
                return new InputNormalizationResult(null,
                    $"Input '{input.Key}' reference declares an unsupported mediaType; a JSON or GeoJSON media type is required.");
            }


        }

        // The catalog bounds the number of references; the shared byte budget bounds
        // their aggregate payload before any resolved values are retained together.
        var remainingBytes = maxArtifactBytes;
        var inputs = request.Inputs.ToBuilder();
        AnalysisPlan? authorizedPlan = null;
        // Local values precede bounded remote identifier lookups. Payload downloads
        // follow resource authorization; each lookup also rechecks all known selectors.
        foreach (var input in request.Inputs.OrderBy(input =>
            TryGetReferenceHref(input.Value, out var href)
                && href.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? 0
                : IsAuthorizationSelector(parameters[input.Key]) ? 1 : 2))
        {
            if (input.Value.ValueKind != JsonValueKind.Object
                || !input.Value.TryGetProperty("href", out var hrefElement))
            {
                continue;
            }

            if (hrefElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(hrefElement.GetString()))
            {
                return new InputNormalizationResult(null, $"Input '{input.Key}' href must be a non-empty string.");
            }

            var href = hrefElement.GetString()!;
            if (!href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                authorizedPlan = await AuthorizeResolvedInputsAsync().ConfigureAwait(false);
            }

            var parameter = parameters[input.Key];
            var fallbackMediaType = parameter.AcceptsGeoJsonDataUri ? "application/geo+json"
                : parameter.ValueType == ProcessParameterValueType.Wkb ? "application/wkb"
                : parameter.ValueType == ProcessParameterValueType.WkbArray ? "application/json"
                : parameter.AcceptsRasterSource ? "application/octet-stream"
                : "text/plain";
            var mediaTypeHint = input.Value.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
            var resolved = await ResolveInputReferenceAsync(
                href,
                mediaTypeHint,
                fallbackMediaType,
                httpClientFactory,
                IsAuthorizationSelector(parameter) ? Math.Min(remainingBytes, 4096) : remainingBytes,
                cancellationToken).ConfigureAwait(false);
            if (resolved.Value.ValueKind == JsonValueKind.Undefined)
            {
                return new InputNormalizationResult(
                    null,
                    $"Input '{input.Key}' reference could not be resolved: {resolved.Error}");
            }

            inputs[input.Key] = BuildQualifiedInput(resolved.Value, resolved.MediaType);
            remainingBytes -= resolved.SizeBytes;
        }

        if (authorizedPlan != null)
        {
            authorizedPlan = await AuthorizeResolvedInputsAsync().ConfigureAwait(false);
        }

        return new InputNormalizationResult(
            request with { Inputs = inputs.ToImmutable() },
            null,
            authorizedPlan);

        async Task<AnalysisPlan> AuthorizeResolvedInputsAsync()
        {
            var authorizationInputs = parameters.Values
                .Where(parameter => parameter.DefaultValue != null)
                .ToDictionary(parameter => parameter.Name, parameter => parameter.DefaultValue!, StringComparer.Ordinal);
            if (authorizedPlan != null)
            {
                foreach (var binding in authorizedPlan.Steps.Single().Inputs)
                {
                    authorizationInputs[binding.Key] = binding.Value;
                }
            }

            foreach (var candidate in inputs)
            {
                if (TryGetReferenceHref(candidate.Value, out _))
                {
                    if (IsAuthorizationSelector(parameters[candidate.Key]))
                    {
                        authorizationInputs.Remove(candidate.Key);
                    }
                    else
                    {
                        // Preserve inline-source precedence without fetching its bytes.
                        authorizationInputs[candidate.Key] = "ogc-unmaterialized-reference";
                    }
                }
                else
                {
                    authorizationInputs[candidate.Key] = JsonElementToCanonicalInput(
                        GetInlineInputValue(candidate.Value, out _));
                }
            }

            return await authorizeReferencesAsync(new AnalysisPlan
            {
                PlanId = "ogc-reference-authorization",
                IntentId = "ogc-reference-authorization",
                Steps = [new AnalysisPlanStep
                {
                    StepId = "ogc-reference-inputs",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = definition.ProcessId,
                    Inputs = authorizationInputs
                }]
            }).ConfigureAwait(false);
        }
    }

    private static bool IsAuthorizationSelector(ProcessParameterSpec parameter)
        => parameter.IsAuthorizationSelector
            || (parameter.ValueType == ProcessParameterValueType.LayerId
                && parameter.LayerAccess != ProcessLayerAccess.None);

    internal static AnalysisPlan PreserveReferenceAuthorization(AnalysisPlan plan, AnalysisPlan authorizedPlan)
    {
        var step = plan.Steps.Single();
        var inputs = new Dictionary<string, string>(authorizedPlan.Steps.Single().Inputs, StringComparer.Ordinal);
        foreach (var input in step.Inputs)
        {
            inputs[input.Key] = input.Value;
        }

        return plan with { Steps = [step with { Inputs = inputs }] };
    }

    private static bool TryGetReferenceHref(JsonElement input, out string href)
    {
        href = string.Empty;
        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("href", out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        href = value.GetString() ?? string.Empty;
        return true;
    }

    private static async Task<ResolvedInputReference> ResolveInputReferenceAsync(
        string href,
        string? mediaTypeHint,
        string fallbackMediaType,
        IHttpClientFactory httpClientFactory,
        long maxArtifactBytes,
        CancellationToken cancellationToken)
    {
        byte[] payload;
        string? mediaType = mediaTypeHint;
        if (href.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryDecodeDataUri(href, maxArtifactBytes, out payload, out var dataMediaType, out var dataError))
            {
                return new ResolvedInputReference(default, null, dataError);
            }

            mediaType ??= dataMediaType;
        }
        else
        {
            var validation = await OutboundHttpUrlValidator.ValidateAsync(href, cancellationToken)
                .ConfigureAwait(false);
            if (!validation.IsValid)
            {
                return new ResolvedInputReference(default, null, validation.ErrorMessage);
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, validation.Uri);
                using var response = await httpClientFactory
                    .CreateClient(OgcProcessInputReferenceHttpClient.Name)
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new ResolvedInputReference(
                        default,
                        null,
                        $"the remote server returned HTTP {(int)response.StatusCode}.");
                }

                if (response.Content.Headers.ContentLength is > 0
                    && response.Content.Headers.ContentLength > maxArtifactBytes)
                {
                    return new ResolvedInputReference(default, null, "the referenced value exceeds the configured input limit.");
                }

                mediaType ??= response.Content.Headers.ContentType?.MediaType;
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var read = await ReadBoundedAsync(stream, maxArtifactBytes, cancellationToken).ConfigureAwait(false);
                if (read == null)
                {
                    return new ResolvedInputReference(default, null, "the referenced value exceeds the configured input limit.");
                }

                payload = read;
            }
            catch (HttpRequestException)
            {
                return new ResolvedInputReference(default, null, "the remote value is unavailable.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ResolvedInputReference(default, null, "the remote value request timed out.");
            }
        }

        mediaType ??= fallbackMediaType;
        try
        {
            if (IsJsonMediaType(mediaType))
            {
                using var document = JsonDocument.Parse(payload);
                return new ResolvedInputReference(document.RootElement.Clone(), mediaType, null, payload.LongLength);
            }

            var scalarValue = GetMediaTypeEssence(mediaType)?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true
                ? System.Text.Encoding.UTF8.GetString(payload)
                : Convert.ToBase64String(payload);
            using var scalar = JsonDocument.Parse(JsonSerializer.Serialize(
                scalarValue,
                OgcProcessesJsonContext.Default.String));
            return new ResolvedInputReference(
                scalar.RootElement.Clone(),
                mediaType ?? "application/octet-stream",
                null,
                payload.LongLength);
        }
        catch (JsonException)
        {
            return new ResolvedInputReference(default, null, "the referenced JSON value is invalid.");
        }
    }

    private static JsonElement BuildQualifiedInput(JsonElement value, string? mediaType)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            if (!string.IsNullOrWhiteSpace(mediaType))
            {
                writer.WriteString("mediaType", mediaType);
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
}
