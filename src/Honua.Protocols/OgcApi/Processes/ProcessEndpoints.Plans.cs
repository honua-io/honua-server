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
    private static bool TryParseAnalysisPlan(
        JsonElement planElement,
        out AnalysisPlan? plan,
        out string? error)
    {
        plan = null;
        error = null;

        if (planElement.ValueKind != JsonValueKind.Object)
        {
            error = "The 'plan' input must be a JSON object.";
            return false;
        }

        if (!TryGetStringProperty(planElement, "planId", "plan_id", out var planId))
        {
            error = "The analysis plan must contain a string 'planId' property.";
            return false;
        }

        var steps = new List<AnalysisPlanStep>();
        if (planElement.TryGetProperty("steps", out var stepsElement))
        {
            if (stepsElement.ValueKind != JsonValueKind.Array)
            {
                error = "The analysis plan 'steps' property must be an array.";
                return false;
            }

            foreach (var stepElement in stepsElement.EnumerateArray())
            {
                if (!TryParseStep(stepElement, out var step, out error))
                {
                    return false;
                }

                steps.Add(step!);
            }
        }

        var outputs = new List<ArtifactKind>();
        if (planElement.TryGetProperty("outputs", out var outputsElement)
            && outputsElement.ValueKind != JsonValueKind.Null)
        {
            if (outputsElement.ValueKind != JsonValueKind.Array)
            {
                error = "The analysis plan 'outputs' property must be an array of artifact kind strings.";
                return false;
            }

            foreach (var outputValue in (outputsElement.EnumerateArray()).Select(outputElement => outputElement.ValueKind == JsonValueKind.String
                    ? outputElement.GetString()
                    : null))
            {
                if (!TryParseArtifactKind(outputValue, out var outputKind))
                {
                    error = $"Unsupported artifact kind '{outputValue}'.";
                    return false;
                }

                outputs.Add(outputKind);
            }
        }

        plan = new AnalysisPlan
        {
            PlanId = planId!,
            IntentId = "ogc-execute",
            Steps = steps,
            Outputs = outputs
        };
        return true;
    }

    private static bool TryBuildAnalysisPlan(
        string processId,
        OgcExecuteRequest request,
        ProcessDefinition? processDefinition,
        IGeometryService geometryService,
        out AnalysisPlan? plan,
        out string? error)
    {
        plan = null;
        error = null;

        if (processDefinition == null)
        {
            if (request.Inputs == null
                || !request.Inputs.TryGetValue("plan", out var planElement)
                || planElement.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                error = "The 'inputs' object must contain a 'plan' property with a non-null analysis plan.";
                return false;
            }

            if (!TryParseAnalysisPlan(planElement, out plan, out error))
            {
                return false;
            }

            // The certification echo fixture is a protocol-only process. A
            // canonical plan is executed as `honua-geoprocessing`, so allowing
            // an echo step here would create a job whose durable protocol
            // identity cannot be handled by the echo executor.
            if (plan!.Steps.Any(step =>
                    string.Equals(
                        step.ProcessId,
                        OgcProcessesCiteEchoFixture.ProcessId,
                        StringComparison.OrdinalIgnoreCase)))
            {
                error = $"Canonical plans cannot contain protocol-only process '{OgcProcessesCiteEchoFixture.ProcessId}'.";
                plan = null;
                return false;
            }

            return true;
        }

        if (request.Inputs == null)
        {
            error = "The 'inputs' object is required.";
            return false;
        }

        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var inputSrid = TryReadInputSrid(request.Inputs);
        foreach (var input in request.Inputs)
        {
            if (input.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                error = $"Input '{input.Key}' must not be null.";
                return false;
            }

            if (OgcProcessesCiteEchoFixture.IsDefinition(processDefinition))
            {
                inputs[input.Key] = input.Value.GetRawText();
                continue;
            }

            var parameter = processDefinition.Parameters.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, input.Key, StringComparison.Ordinal));
            var effectiveValue = GetInlineInputValue(input.Value, out var mediaType);
            if (effectiveValue.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                error = $"Input '{input.Key}' must not be null.";
                return false;
            }

            if (parameter?.AcceptsGeoJsonDataUri == true
                && !string.IsNullOrWhiteSpace(mediaType)
                && !IsJsonMediaType(mediaType))
            {
                error = $"Input '{input.Key}' declares an unsupported mediaType; a JSON or GeoJSON media type is required.";
                return false;
            }

            if (parameter?.ValueType == ProcessParameterValueType.Wkb
                && !string.IsNullOrWhiteSpace(mediaType)
                && !string.Equals(GetMediaTypeEssence(mediaType), "application/wkb", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(GetMediaTypeEssence(mediaType), "application/geo+json", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Input '{input.Key}' declares an unsupported mediaType.";
                return false;
            }

            if (parameter?.ValueType == ProcessParameterValueType.Wkb
                && string.Equals(GetMediaTypeEssence(mediaType), "application/wkb", StringComparison.OrdinalIgnoreCase))
            {
                if (effectiveValue.ValueKind != JsonValueKind.String)
                {
                    error = $"Input '{input.Key}' application/wkb value must be a base64 string.";
                    return false;
                }

                inputs[input.Key] = effectiveValue.GetString() ?? string.Empty;
            }
            else if (parameter?.ValueType == ProcessParameterValueType.Wkb
                && effectiveValue.ValueKind == JsonValueKind.Object)
            {
                if (!TryConvertGeoJsonInput(
                        input.Key,
                        effectiveValue,
                        inputSrid,
                        geometryService,
                        out var normalized,
                        out error))
                {
                    return false;
                }

                inputs[input.Key] = normalized!;
            }
            else
            {
                inputs[input.Key] = parameter?.AcceptsGeoJsonDataUri == true
                    && effectiveValue.ValueKind == JsonValueKind.Object
                        ? "data:application/geo+json;base64," + Convert.ToBase64String(
                            System.Text.Encoding.UTF8.GetBytes(effectiveValue.GetRawText()))
                        : JsonElementToCanonicalInput(effectiveValue);
            }
        }

        var prefix = OgcPlanIdPrefix(processDefinition);
        plan = new AnalysisPlan
        {
            PlanId = ProtocolPlanId.Create(prefix, idempotencyKey: null),
            IntentId = $"ogc-process:{processDefinition.ProcessId}",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = prefix,
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = processDefinition.ProcessId,
                    Inputs = inputs
                }
            ],
            Outputs = processDefinition.OutputArtifactKinds
        };

        return true;
    }

    private static string OgcPlanIdPrefix(ProcessDefinition definition)
        => $"ogc-{definition.ProcessId.Replace(".", "-", StringComparison.Ordinal)}";

    private static int? TryReadInputSrid(ImmutableDictionary<string, JsonElement> inputs)
    {
        if (!inputs.TryGetValue("srid", out var srid))
        {
            return null;
        }

        srid = GetInlineInputValue(srid, out _);
        if (srid.ValueKind == JsonValueKind.Number && srid.TryGetInt32(out var numeric))
        {
            return numeric;
        }

        return srid.ValueKind == JsonValueKind.String
            && int.TryParse(srid.GetString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var text)
            ? text
            : null;
    }

    internal static bool TryConvertGeoJsonInput(
        string inputName,
        JsonElement input,
        int? srid,
        IGeometryService geometryService,
        out string? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        var geoJson = input;
        var isDirectGeoJson = input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String;
        if (!isDirectGeoJson && input.TryGetProperty("value", out var value))
        {
            if (input.TryGetProperty("mediaType", out var mediaType)
                && (mediaType.ValueKind != JsonValueKind.String
                    || !string.Equals(mediaType.GetString(), "application/geo+json", StringComparison.OrdinalIgnoreCase)))
            {
                error = $"Input '{inputName}' declares an unsupported mediaType.";
                return false;
            }

            geoJson = value;
        }

        if (geoJson.ValueKind != JsonValueKind.Object)
        {
            error = $"Input '{inputName}' GeoJSON value must be an object.";
            return false;
        }

        try
        {
            var wkb = geometryService.ConvertGeoJsonToWkb(
                geoJson.GetRawText(),
                srid,
                allowContainers: true);
            if (wkb == null || wkb.Length == 0)
            {
                error = $"Input '{inputName}' must contain a GeoJSON geometry.";
                return false;
            }

            normalized = Convert.ToBase64String(wkb);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            error = $"Input '{inputName}' must contain valid GeoJSON geometry.";
            return false;
        }
    }

    private static string JsonElementToCanonicalInput(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
            _ => element.GetRawText()
        };
}
