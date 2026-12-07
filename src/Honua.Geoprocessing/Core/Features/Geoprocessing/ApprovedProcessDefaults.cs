// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

// A proposal records the catalog default of every parameter the plan leaves out, so the person
// approves the values that will actually run. If a default changes before the approved plan
// starts, the plan is refused rather than run with a value nobody approved.
internal static class ApprovedProcessDefaults
{
    private const string Prefix = "approved-default.";

    private const string Marker = Prefix + "version";

    public static Dictionary<string, string> Pin(AnalysisPlan plan, IProcessCatalog catalog)
    {
        var pins = new Dictionary<string, string>(StringComparer.Ordinal) { [Marker] = "1" };
        for (var stepIndex = 0; stepIndex < plan.Steps.Count; stepIndex++)
        {
            var step = plan.Steps[stepIndex];
            var definition = string.IsNullOrWhiteSpace(step.ProcessId) ? null : catalog.GetProcess(step.ProcessId);
            foreach (var parameter in definition?.Parameters ?? [])
            {
                if (parameter.DefaultValue is { } value
                    && !step.Inputs.Keys.Contains(parameter.Name, StringComparer.OrdinalIgnoreCase))
                {
                    pins[$"{Prefix}{stepIndex}.{parameter.Name}"] = value;
                }
            }
        }

        return pins;
    }

    public static void Verify(AnalysisPlan plan, IProcessCatalog catalog, IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || !metadata.ContainsKey(Marker))
        {
            return;
        }

        var approved = metadata.Where(entry => entry.Key.StartsWith(Prefix, StringComparison.Ordinal)).ToList();
        var current = Pin(plan, catalog);
        if (current.Count != approved.Count
            || approved.Exists(entry => !current.TryGetValue(entry.Key, out var value) || value != entry.Value))
        {
            throw new GeoprocessingPreconditionFailedException(
                "A process default changed after the plan was approved, so it did not run. Propose the plan again.");
        }
    }
}
