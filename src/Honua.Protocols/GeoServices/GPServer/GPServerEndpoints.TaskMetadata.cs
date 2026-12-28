// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.Protocols.GeoServices.GPServer.Models;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    // A catalog process id suppresses an alias of the same name, compared case-insensitively, so the published task list never gives one name two meanings.
    internal static IEnumerable<string> BuildPublishedTaskNames(IProcessCatalog processCatalog)
    {
        var processes = processCatalog.ListProcesses();
        var encodingPrefix = GPServerTaskNames.GetEncodingPrefix(processes);
        var processIds = new HashSet<string>(processes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var process in processes)
        {
            processIds.Add(process.ProcessId);
        }

        foreach (var process in processes)
        {
            // GPServer is a JOB entry point: it lists exactly the operations whose
            // catalog declaration includes that entry point. Protocol-only and
            // workflow-only operations stay out because they are reached through a
            // different entry point, and nothing is advertised here that cannot be
            // submitted here.
            if (!GPServerExecutionPolicy.IsJobCallable(process))
            {
                continue;
            }

            yield return GPServerTaskNames.Encode(process.ProcessId, encodingPrefix);

            var alias = GetTaskAlias(process.ProcessId);
            if (alias != null && !processIds.Contains(alias))
            {
                yield return alias;
            }

            if (!string.IsNullOrWhiteSpace(process.GPServerTaskName)
                && !processIds.Contains(process.GPServerTaskName)
                && !string.Equals(process.GPServerTaskName, alias, StringComparison.OrdinalIgnoreCase))
            {
                yield return process.GPServerTaskName;
            }
        }
    }

    // An exact catalog process id wins over an alias, and a case-insensitive catalog match bypasses the alias table so a process named Buffer owns every casing of that name.
    internal static ProcessDefinition? ResolveTaskDefinition(IProcessCatalog processCatalog, string? taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName))
        {
            return null;
        }

        var byProcessId = processCatalog.GetProcess(taskName);
        if (byProcessId != null)
        {
            return byProcessId;
        }

        var processes = processCatalog.ListProcesses();
        var encodingPrefix = GPServerTaskNames.GetEncodingPrefix(processes);
        if (taskName.StartsWith(encodingPrefix, StringComparison.Ordinal))
        {
            return processes.FirstOrDefault(process => GPServerExecutionPolicy.IsJobCallable(process) &&
                string.Equals(GPServerTaskNames.Encode(process.ProcessId, encodingPrefix), taskName, StringComparison.Ordinal));
        }

        if (ResolveAliasProcessId(taskName) is { } processId)
        {
            if (IsAliasShadowedByCatalogProcess(processCatalog, taskName))
            {
                return null;
            }

            if (processCatalog.GetProcess(processId) is { } aliasedProcess)
            {
                return aliasedProcess;
            }
        }

        return ResolveByTaskName(processes, taskName);
    }

    private static ProcessDefinition? ResolveByTaskName(
        IReadOnlyList<ProcessDefinition> processes,
        string taskName)
    {
        if (processes.Any(process => string.Equals(process.ProcessId, taskName, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return processes.FirstOrDefault(process =>
            GPServerExecutionPolicy.IsJobCallable(process)
            && !string.IsNullOrWhiteSpace(process.GPServerTaskName)
            && string.Equals(process.GPServerTaskName, taskName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAliasShadowedByCatalogProcess(IProcessCatalog processCatalog, string taskName)
    {
        return processCatalog.ListProcesses()
            .Any(process => string.Equals(process.ProcessId, taskName, StringComparison.OrdinalIgnoreCase));
    }

    internal static GPTaskInfoResponse BuildTaskInfo(string taskName, ProcessDefinition definition)
    {
        var parameters = new List<GPParameterInfo>(definition.Parameters.Count + definition.OutputArtifactKinds.Count);
        var parameterPrefix = GPServerParameterNames.GetEncodingPrefix(definition);
        foreach (var parameter in definition.Parameters)
        {
            parameters.Add(new GPParameterInfo
            {
                Name = RoutingProcessDefinitions.Handles(definition.ProcessId) ? RoutingAsyncWebTools.InputName(parameter.Name, definition.ProcessId)
                    : GPServerParameterNames.Publish(parameter.Name, parameterPrefix),
                DisplayName = parameter.DisplayName,
                Description = parameter.Description,
                DataType = parameter.AcceptsGeoJsonDataUri
                    ? "GPFeatureRecordSetLayer"
                    : FormatDataType(parameter.ValueType),
                Direction = "esriGPParameterDirectionInput",
                DefaultValue = RoutingProcessDefinitions.Handles(definition.ProcessId) && parameter.AcceptsGeoJsonDataUri
                    ? RoutingAsyncWebTools.DefaultFeatureSet(parameter.Name)
                    : GPServerParameterTranslation.TranslateDefaultValue(parameter),
                ParameterType = parameter.Required
                    ? "esriGPParameterTypeRequired"
                    : "esriGPParameterTypeOptional",
                ChoiceList = parameter.AllowedValues is { Count: > 0 } allowed
                    ? [.. allowed]
                    : null
            });
        }

        for (var index = 0; index < definition.OutputArtifactKinds.Count; index++)
        {
            var kind = definition.OutputArtifactKinds[index];
            var outputName = RoutingProcessDefinitions.Handles(definition.ProcessId) ? RoutingAsyncWebTools.Outputs(definition.ProcessId)[index]
                : BuildOutputParameterName(kind, index, definition.OutputArtifactKinds);
            parameters.Add(new GPParameterInfo
            {
                Name = outputName,
                DisplayName = outputName,
                Description = $"Output artifact of type {kind}.",
                DataType = outputName == "Solve_Succeeded" ? "GPBoolean" : FormatDataType(kind),
                Direction = "esriGPParameterDirectionOutput",
                // Mutually exclusive outputs must NOT all be advertised as
                // required: exactly one is produced per run, so a client that
                // enumerates required outputs from task metadata would otherwise
                // wait forever for the alternative that never arrives.
                ParameterType = definition.OutputsAreAlternatives
                    ? "esriGPParameterTypeOptional"
                    : "esriGPParameterTypeRequired"
            });
        }

        return new GPTaskInfoResponse
        {
            // Echo back whichever name the caller addressed the task by (internal
            // process ID or GSR alias) so a client that fetched the tasks list and is
            // now round-tripping task-info sees a consistent "name" for the entry it
            // picked, matching how a real GSR GPServer task-info response's "name"
            // mirrors the address used.
            Name = taskName,
            DisplayName = definition.Title,
            Description = definition.Description,
            Category = definition.Category,
            HelpUrl = string.Empty,
            // The advertised type is asynchronous. `execute` is an additional route for
            // the tasks that GPServerExecutionPolicy.IsSynchronous allows.
            ExecutionType = "esriExecutionTypeAsynchronous",
            Parameters = [.. parameters]
        };
    }

    private static string BuildOutputParameterName(
        ArtifactKind kind,
        int index,
        IReadOnlyList<ArtifactKind> allKinds)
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

        var duplicateCount = allKinds.Count(candidate => candidate == kind);
        if (duplicateCount <= 1)
        {
            return baseName;
        }

        var ordinal = 1;
        for (var i = 0; i <= index; i++)
        {
            if (allKinds[i] == kind)
            {
                ordinal++;
            }
        }

        return $"{baseName}{ordinal - 1}";
    }

    private static string[] ResolvePublishedOutputParameterNames(
        ExecutionJobRecord job,
        AnalysisResultPackage resultPackage)
    {
        if (resultPackage.Artifacts.Count == 0)
        {
            return [];
        }

        var allKinds = resultPackage.Artifacts.Select(artifact => artifact.Kind).ToArray();
        var names = new string[resultPackage.Artifacts.Count];
        for (var index = 0; index < resultPackage.Artifacts.Count; index++)
        {
            names[index] = ResolvePublishedOutputParameterName(
                job,
                resultPackage.Artifacts[index],
                index,
                allKinds);
        }

        return names;
    }

    private static ArtifactRef? ResolveArtifactByPublishedOutputName(
        ExecutionJobRecord job,
        AnalysisResultPackage resultPackage,
        string requestedParamName,
        out string? publishedName)
    {
        var allKinds = resultPackage.Artifacts.Select(artifact => artifact.Kind).ToArray();
        for (var index = 0; index < resultPackage.Artifacts.Count; index++)
        {
            var artifact = resultPackage.Artifacts[index];
            var outputName = ResolvePublishedOutputParameterName(job, artifact, index, allKinds);
            if (!string.Equals(outputName, requestedParamName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            publishedName = outputName;
            return artifact;
        }

        publishedName = null;
        return null;
    }

    private static string ResolvePublishedOutputParameterName(
        ExecutionJobRecord job,
        ArtifactRef artifact,
        int index,
        IReadOnlyList<ArtifactKind> allKinds)
    {
        if (artifact.Metadata.TryGetValue(
                GPServerParameterTranslation.OutputParameterMetadataKey,
                out var metadataName) &&
            !string.IsNullOrWhiteSpace(metadataName))
        {
            return metadataName;
        }

        if (artifact.Metadata.TryGetValue("customArtifact", out var isCustom)
            && string.Equals(isCustom, "true", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(artifact.Label))
        {
            return artifact.Label;
        }

        if (job.Spec.Parameters.TryGetValue($"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}{index}", out var storedName) &&
            !string.IsNullOrWhiteSpace(storedName))
        {
            return storedName;
        }

        if (job.Spec.Parameters.TryGetValue($"{GeoprocessingProtocolMetadataKeys.GPServerOutputNamePrefix}{index}", out storedName) &&
            !string.IsNullOrWhiteSpace(storedName))
        {
            return storedName;
        }

        return BuildOutputParameterName(artifact.Kind, index, allKinds);
    }
}
