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
    internal static bool TryParseStep(
        JsonElement stepElement,
        out AnalysisPlanStep? step,
        out string? error)
    {
        step = null;
        error = null;

        if (stepElement.ValueKind != JsonValueKind.Object)
        {
            error = "Each step in the analysis plan must be a JSON object.";
            return false;
        }

        var stepId = TryGetStringProperty(stepElement, "stepId", "step_id", out var parsedStepId)
            ? parsedStepId ?? string.Empty
            : string.Empty;

        if (!TryGetStringProperty(stepElement, "kind", null, out var stepKindValue))
        {
            error = $"Step '{stepId}' is missing a 'kind' property.";
            return false;
        }

        if (!TryParseStepKind(stepKindValue, out var stepKind))
        {
            error = $"Step '{stepId}' has unsupported step kind '{stepKindValue}'.";
            return false;
        }

        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (stepElement.TryGetProperty("inputs", out var inputsElement)
            && inputsElement.ValueKind != JsonValueKind.Null)
        {
            if (inputsElement.ValueKind != JsonValueKind.Object)
            {
                error = $"Step '{stepId}' inputs must be a JSON object.";
                return false;
            }

            foreach (var property in inputsElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    error = $"Step '{stepId}' input '{property.Name}' must be a string value.";
                    return false;
                }

                inputs[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }

        var dependsOn = new List<string>();
        if (stepElement.TryGetProperty("dependsOn", out var dependsOnElement)
            || stepElement.TryGetProperty("depends_on", out dependsOnElement))
        {
            if (dependsOnElement.ValueKind is not JsonValueKind.Array and not JsonValueKind.Null)
            {
                error = $"Step '{stepId}' dependsOn must be an array of step identifiers.";
                return false;
            }

            if (dependsOnElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var dependencyElement in dependsOnElement.EnumerateArray())
                {
                    if (dependencyElement.ValueKind != JsonValueKind.String)
                    {
                        error = $"Step '{stepId}' dependsOn values must be strings.";
                        return false;
                    }

                    dependsOn.Add(dependencyElement.GetString() ?? string.Empty);
                }
            }
        }

        var rasterSources = new Dictionary<string, RasterSourceDescriptor>(StringComparer.Ordinal);
        if (stepElement.TryGetProperty("rasterSources", out var rasterSourcesElement)
            || stepElement.TryGetProperty("raster_sources", out rasterSourcesElement))
        {
            if (rasterSourcesElement.ValueKind != JsonValueKind.Object)
            {
                error = $"Step '{stepId}' rasterSources must be a JSON object.";
                return false;
            }

            foreach (var property in rasterSourcesElement.EnumerateObject())
            {
                try
                {
                    rasterSources[property.Name] = RasterSourceJson.Deserialize(
                        property.Value.GetRawText());
                }
                catch (JsonException)
                {
                    error = $"Step '{stepId}' raster source '{property.Name}' is invalid.";
                    return false;
                }
            }
        }

        TryGetStringProperty(stepElement, "processId", "process_id", out var stepProcessId);

        step = new AnalysisPlanStep
        {
            StepId = stepId,
            Kind = stepKind,
            ProcessId = stepProcessId,
            Inputs = inputs,
            RasterSources = rasterSources,
            DependsOn = dependsOn
        };
        return true;
    }

    private static bool TryParseStepKind(string? value, out AnalysisPlanStepKind kind)
    {
        if (string.Equals(value, "queryFeatures", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisPlanStepKind.QueryFeatures;
            return true;
        }

        if (string.Equals(value, "geoprocess", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisPlanStepKind.Geoprocess;
            return true;
        }

        if (string.Equals(value, "aggregate", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisPlanStepKind.Aggregate;
            return true;
        }

        if (string.Equals(value, "renderMap", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisPlanStepKind.RenderMap;
            return true;
        }

        if (string.Equals(value, "export", StringComparison.OrdinalIgnoreCase))
        {
            kind = AnalysisPlanStepKind.Export;
            return true;
        }

        kind = default;
        return false;
    }

    private static bool TryParseArtifactKind(string? value, out ArtifactKind kind)
    {
        if (string.Equals(value, "scalar", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.Scalar;
            return true;
        }

        if (string.Equals(value, "featureLayer", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.FeatureLayer;
            return true;
        }

        if (string.Equals(value, "table", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.Table;
            return true;
        }

        if (string.Equals(value, "raster", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.Raster;
            return true;
        }

        if (string.Equals(value, "file", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.File;
            return true;
        }

        if (string.Equals(value, "report", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.Report;
            return true;
        }

        if (string.Equals(value, "map", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.Map;
            return true;
        }

        if (string.Equals(value, "appBundle", StringComparison.OrdinalIgnoreCase))
        {
            kind = ArtifactKind.AppBundle;
            return true;
        }

        kind = default;
        return false;
    }

    private static bool TryGetStringProperty(
        JsonElement element,
        string propertyName,
        string? alternatePropertyName,
        out string? value)
    {
        if ((element.TryGetProperty(propertyName, out var property)
                || (alternatePropertyName != null && element.TryGetProperty(alternatePropertyName, out property)))
            && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return true;
        }

        value = null;
        return false;
    }

    internal static IResult FormatOgcAuthError(Core.Features.Security.Abstractions.AccessDecision decision)
        => FormatOgcAuthError(decision.RequiresAuthentication);

    internal static IResult FormatOgcAuthError(bool requiresAuthentication)
    {
        if (requiresAuthentication)
        {
            return OgcProcessesResults.Error(
                StatusCodes.Status401Unauthorized,
                "Authentication required",
                "Authentication is required for this operation.");
        }

        return OgcProcessesResults.Error(
            StatusCodes.Status403Forbidden,
            "Permission denied",
            "You do not have permission to perform this operation.");
    }

    internal static IResult FormatOgcApprovalError(ApprovalRequirement approval)
        => FormatOgcApprovalError(
            approval.PolicyRef ?? "unknown",
            $"This operation requires approval (policy: {approval.PolicyRef}). Contact an administrator to request approval for this operation.");

    internal static IResult FormatOgcApprovalError(string policyRef, string? detail)
        => OgcProcessesResults.Error(
            StatusCodes.Status403Forbidden,
            "Approval required",
            string.IsNullOrWhiteSpace(detail)
                ? $"This operation requires approval (policy: {policyRef}). Contact an administrator to request approval for this operation."
                : detail);
}
