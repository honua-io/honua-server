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
    private static OgcProcessSummary ToOgcProcessSummary(ProcessDefinition definition, string baseUrl)
        => new()
        {
            Id = definition.ProcessId,
            Title = definition.Title,
            Description = definition.Description,
            Version = "1.0.0",
            JobControlOptions = BuildOgcJobControlOptions(definition),
            OutputTransmission = ImmutableArray.Create("value"),
            Links = ImmutableArray.Create(
                Link.Create(
                    $"{baseUrl}{BasePath}/processes/{Uri.EscapeDataString(definition.ProcessId)}",
                    RelationTypes.Self,
                    MediaTypes.Json,
                    "Process description"))
        };

    private static bool IsPublishedOgcProcess(ProcessDefinition definition)
        => ProcessExecutionCapabilityCatalog.IsOgcCallable(definition)
           || OgcProcessesCiteEchoFixture.IsDefinition(definition);

    private static OgcProcessDescription ToOgcProcessDescription(ProcessDefinition definition, string baseUrl)
        => new()
        {
            Id = definition.ProcessId,
            Title = definition.Title,
            Description = $"{definition.Description} Execution supports the catalog-advertised job-control modes and returns outputs using the advertised value transmission.",
            Version = "1.0.0",
            JobControlOptions = BuildOgcJobControlOptions(definition),
            OutputTransmission = ImmutableArray.Create("value"),
            Inputs = definition.Parameters
                .ToImmutableDictionary(
                    parameter => parameter.Name,
                    ToOgcInputDescription,
                    StringComparer.Ordinal),
            Outputs = BuildOgcOutputDescriptions(definition),
            Links = ImmutableArray.Create(
                Link.Create(
                    $"{baseUrl}{BasePath}/processes/{Uri.EscapeDataString(definition.ProcessId)}",
                    RelationTypes.Self,
                    MediaTypes.Json,
                    "This document"),
                Link.Create(
                    $"{baseUrl}{BasePath}/processes/{Uri.EscapeDataString(definition.ProcessId)}/execution",
                    "http://www.opengis.net/def/rel/ogc/1.0/execute",
                    MediaTypes.Json,
                    "Execute process"),
                Link.Create(
                    $"{baseUrl}{BasePath}/processes/{Uri.EscapeDataString(definition.ProcessId)}/agents",
                    RelationTypes.DescribedBy,
                    MediaTypes.Json,
                    "Agent note"))
        };

    private static ImmutableArray<string> BuildOgcJobControlOptions(ProcessDefinition definition)
    {
        var options = ImmutableArray.CreateBuilder<string>(2);
        if ((definition.SupportedExecutionModes & ProcessExecutionModes.Async) != 0)
        {
            options.Add("async-execute");
        }

        if ((definition.SupportedExecutionModes & ProcessExecutionModes.Sync) != 0)
        {
            options.Add("sync-execute");
        }

        return options.ToImmutable();
    }

    private static OgcProcessIoDescription ToOgcInputDescription(ProcessParameterSpec parameter)
        => new()
        {
            Title = parameter.DisplayName,
            Description = parameter.Required
                ? $"{parameter.Description} Required."
                : parameter.Description,
            MinOccurs = parameter.Required ? 1 : 0,
            Schema = new OgcProcessIoSchema
            {
                Type = parameter.ValueType == ProcessParameterValueType.Wkb || parameter.AcceptsGeoJsonDataUri
                    ? null
                    : parameter.ValueType switch
                    {
                        ProcessParameterValueType.WholeNumber or ProcessParameterValueType.Srid => "integer",
                        ProcessParameterValueType.FloatingPoint => "number",
                        ProcessParameterValueType.Flag => "boolean",
                        ProcessParameterValueType.WkbArray => "array",
                        _ => "string"
                    },
                ContentMediaType = parameter.ValueType switch
                {
                    ProcessParameterValueType.WkbArray => "application/json",
                    _ => null
                },
                OneOf = parameter.ValueType == ProcessParameterValueType.Wkb || parameter.AcceptsGeoJsonDataUri
                    ? ImmutableArray.Create(
                        new OgcProcessIoSchema
                        {
                            Type = "string",
                            Format = parameter.AcceptsGeoJsonDataUri ? "uri" : "byte",
                            ContentMediaType = parameter.AcceptsGeoJsonDataUri ? null : "application/wkb"
                        },
                        new OgcProcessIoSchema
                        {
                            Type = "object",
                            ContentMediaType = "application/geo+json"
                        })
                    : null
            }
        };

    private static ImmutableDictionary<string, OgcProcessIoDescription> BuildOgcOutputDescriptions(
        ProcessDefinition definition)
    {
        var outputs = ImmutableDictionary.CreateBuilder<string, OgcProcessIoDescription>(StringComparer.Ordinal);
        for (var index = 0; index < definition.OutputArtifactKinds.Count; index++)
        {
            var kind = definition.OutputArtifactKinds[index];
            var name = BuildOutputName(kind, index, definition.OutputArtifactKinds);
            outputs[name] = new OgcProcessIoDescription
            {
                Title = name,
                Description = $"Artifact result of type {kind}.",
                Schema = GetDefaultOutputSchema(kind)
            };
        }

        return outputs.ToImmutable();
    }

    internal static string GetDefaultOutputContentMediaType(ArtifactKind kind)
        => kind switch
        {
            ArtifactKind.FeatureLayer => "application/geo+json",
            ArtifactKind.Raster => "image/tiff",
            ArtifactKind.Table or ArtifactKind.Report or ArtifactKind.Scalar or ArtifactKind.Map => MediaTypes.Json,
            ArtifactKind.File or ArtifactKind.AppBundle => "application/octet-stream",
            _ => "application/octet-stream"
        };

    internal static OgcProcessIoSchema GetDefaultOutputSchema(ArtifactKind kind)
    {
        var isBinary = kind is ArtifactKind.Raster or ArtifactKind.File or ArtifactKind.AppBundle;
        return new OgcProcessIoSchema
        {
            Type = isBinary ? "string" : "object",
            Format = isBinary ? "binary" : null,
            ContentMediaType = GetDefaultOutputContentMediaType(kind)
        };
    }

    internal static bool TryAddOutputBindings(
        Dictionary<string, string> metadata,
        ProcessDefinition definition,
        ImmutableDictionary<string, JsonElement>? requestedOutputs,
        out string? error)
    {
        error = null;
        var available = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < definition.OutputArtifactKinds.Count; index++)
        {
            var outputName = BuildOutputName(
                definition.OutputArtifactKinds[index],
                index,
                definition.OutputArtifactKinds);
            available[outputName] = index;
        }

        if (requestedOutputs is { Count: > 0 })
        {
            var unknown = requestedOutputs.Keys
                .Where(outputName => !available.ContainsKey(outputName))
                .OrderBy(outputName => outputName, StringComparer.Ordinal)
                .ToArray();
            if (unknown.Length > 0)
            {
                error = $"Unknown output(s) for process '{definition.ProcessId}': {string.Join(", ", unknown)}.";
                return false;
            }

            foreach (var requestedOutput in requestedOutputs)
            {
                if (requestedOutput.Value.ValueKind != JsonValueKind.Object)
                {
                    error = $"Output '{requestedOutput.Key}' must be an object.";
                    return false;
                }

                var unsupportedProperties = requestedOutput.Value
                    .EnumerateObject()
                    .Where(property => !string.Equals(
                        property.Name,
                        "transmissionMode",
                        StringComparison.Ordinal))
                    .Select(property => property.Name)
                    .OrderBy(property => property, StringComparer.Ordinal)
                    .ToArray();
                if (unsupportedProperties.Length > 0)
                {
                    error = $"Output '{requestedOutput.Key}' contains unsupported field(s): "
                        + $"{string.Join(", ", unsupportedProperties)}.";
                    return false;
                }

                if (requestedOutput.Value.TryGetProperty("transmissionMode", out var transmissionMode)
                    && (transmissionMode.ValueKind != JsonValueKind.String
                        || !string.Equals(
                            transmissionMode.GetString(),
                            "value",
                            StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"Output '{requestedOutput.Key}' only supports value transmission.";
                    return false;
                }
            }
        }

        var selected = available.Keys
            .Where(outputName => requestedOutputs is not { Count: > 0 }
                || requestedOutputs.ContainsKey(outputName))
            .OrderBy(outputName => available[outputName])
            .ToArray();
        foreach (var outputName in selected)
        {
            // Bind the advertised name to its original artifact slot. The durable
            // plan retains the process definition's complete output-kind ordering,
            // so compacting a non-leading selection into slot zero would relabel a
            // different artifact and make result filtering return the wrong output.
            metadata[$"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}{available[outputName]}"] = outputName;
        }

        return true;
    }

    private static string BuildOutputName(ArtifactKind kind, int index, IReadOnlyList<ArtifactKind> allKinds)
    {
        var baseName = kind switch
        {
            ArtifactKind.FeatureLayer => "outputFeatureLayer",
            ArtifactKind.Table => "outputTable",
            ArtifactKind.Raster => "outputRaster",
            ArtifactKind.File => "outputFile",
            ArtifactKind.Report => "outputReport",
            ArtifactKind.Map => "outputMap",
            ArtifactKind.Scalar => "outputScalar",
            ArtifactKind.AppBundle => "outputBundle",
            _ => "output"
        };

        if (allKinds.Count(candidate => candidate == kind) <= 1)
        {
            return baseName;
        }

        var ordinal = 0;
        for (var i = 0; i <= index; i++)
        {
            if (allKinds[i] == kind)
            {
                ordinal++;
            }
        }

        return $"{baseName}{ordinal}";
    }
}
