// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

// A raster and a feature dataset can have the same storage layer number.
internal readonly record struct JobInputDataset(int StorageLayerId, bool IsRaster);

internal sealed record JobInputLineage
{
    public required IReadOnlySet<JobInputDataset> Layers { get; init; }

    // False when the job read data through a selector other than a layer id (such as a managed
    // dataset), whose audience cannot be checked from the job record.
    public required bool IsComplete { get; init; }
}

// The catalog layers a completed job read, recovered from its durable spec. A step input counts
// when any process in the job declares a selector parameter of that name, so the lineage can only
// err towards including a source.
internal static class JobInputLayers
{
    public static JobInputLineage Read(ExecutionJobRecord job, IProcessCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(catalog);

        var parameters = job.Spec.Parameters;
        var selectors = SelectorParameters(parameters, catalog);
        var layers = new HashSet<JobInputDataset>();
        var isComplete = true;
        foreach (var (key, value) in parameters)
        {
            var name = key.StartsWith(ExecutionJobParameterKeys.GeoprocessingStepInputPrefix, StringComparison.Ordinal)
                ? key[(key.LastIndexOf('.') + 1)..]
                : null;
            if (name is null || string.IsNullOrWhiteSpace(value) || !selectors.TryGetValue(name, out var declared))
            {
                continue;
            }

            if (declared.All(static selector => selector.Type == ProcessParameterValueType.LayerId)
                && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
            {
                layers.UnionWith(declared.Select(selector => new JobInputDataset(layerId, selector.IsRaster)));
            }
            else
            {
                isComplete = false;
            }
        }

        return new JobInputLineage { Layers = layers, IsComplete = isComplete };
    }

    private static Dictionary<string, HashSet<(ProcessParameterValueType Type, bool IsRaster)>> SelectorParameters(
        IReadOnlyDictionary<string, string> parameters,
        IProcessCatalog catalog)
    {
        var selectors = new Dictionary<string, HashSet<(ProcessParameterValueType Type, bool IsRaster)>>(StringComparer.OrdinalIgnoreCase);
        if (!parameters.TryGetValue(ExecutionJobParameterKeys.GeoprocessingProcessDefinitions, out var definitions))
        {
            return selectors;
        }

        var processIds = definitions.Split(
            ExecutionJobParameterKeys.MetadataListSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var processId in processIds)
        {
            if (catalog.GetProcess(processId) is not { } definition)
            {
                continue;
            }

            foreach (var parameter in definition.Parameters)
            {
                if (parameter.ValueType == ProcessParameterValueType.LayerId || parameter.IsAuthorizationSelector)
                {
                    if (!selectors.TryGetValue(parameter.Name, out var declared))
                    {
                        selectors[parameter.Name] = declared = [];
                    }

                    declared.Add((parameter.ValueType, PlanLayerReferences.NamesRaster(definition, parameter)));
                }
            }
        }

        return selectors;
    }
}
