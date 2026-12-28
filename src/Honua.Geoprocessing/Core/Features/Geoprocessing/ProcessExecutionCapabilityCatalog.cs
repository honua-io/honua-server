// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static class ProcessExecutionCapabilityCatalog
{
    internal static readonly string[] NonVectorJobProcessIds =
    [
        "import.dataset",
        "imagery.classify",
        "surface.slope",
        "surface.aspect",
        "surface.hillshade",
        "surface.rugosity-tri",
        "surface.rugosity-tpi",
        "surface.roughness",
        "raster.clip",
        "raster.reproject",
        "raster.statistics",
        "raster.histogram",
        "raster.zonal-statistics",
        "raster.resample",
        "raster.interpolate-idw",
        "raster.interpolate-kriging",
        "raster.mosaic",
        "raster.map-algebra",
        "raster.spectral-index",
        "raster.reclassify",
        "proximity.euclidean-distance",
        "proximity.euclidean-allocation",
        "surface.contour",
        "surface.viewshed",
        "conversion.polygonize",
        "conversion.rasterize",
        "conversion.raster-format",
        "conversion.raster-reproject",
        "pcloud.translate",
        "gdal.gdalwarp",
        "gdal.ogr2ogr",
    ];

    private static readonly FrozenSet<string> JobProcessIds = IdSet([
        "routing.closest-facilities",
        "routing.od-cost-matrix",
        "routing.location-allocation",
        "geometry.buffer",
        "geometry.simplify",
        "geometry.project",
        "geometry.make-valid",
        "geometry.union",
        "geometry.intersect",
        "geometry.clip",
        "geometry.difference",
        "geometry.area",
        "geometry.length",
        "geometry.centroid",
        "geometry.convex-hull",
        "geometry.dissolve",
        "geometry.snap",
        "analytics.spatial-join-managed",
        "analytics.cluster-managed",
        "analytics.buffer-aggregate-managed",
        "analytics.density-managed",
        "analytics.hotspot-managed",
        "analytics.buffer-aggregate",
        "conversion.feature-project",
        "generalization.dissolve",
        "generalization.simplify-layer",
        "analytics.spatial-join",
        "enrichment.enrich",
        "overlay.clip",
        "overlay.intersect",
        "overlay.union",
        "overlay.erase",
        "overlay.merge",
        "overlay.split",
        "data-management.append",
        "data-management.copy-features",
        "conversion.geometry-format",
        "proximity.near",
        "proximity.near-table",
        "statistics.summarize",
        "statistics.frequency",
        "statistics.calculate",
        "transform.attribute-rename",
        "transform.attribute-cast",
        "transform.computed-field",
        "transform.attribute-filter",
        "transform.attribute-join",
        "transform.aggregate",
        "transform.pivot",
        "transform.unpivot",
        "transform.spatial-filter",
        "transform.clip",
        "transform.dedup",
        "transform.reproject",
        .. NonVectorJobProcessIds,
        "sink.honua-layer"]);

    private static readonly FrozenSet<string> ProtocolOnlyProcessIds = IdSet([
        "analytics.cluster",
        "analytics.density",
        "data-management.delete-features",
        "data-management.calculate-field"]);

    private static readonly FrozenSet<string> WorkflowOnlyProcessIds = IdSet([
        "source.geojson",
        "source.csv",
        "source.honua-layer",
        "source.esri-featureserver",
        "source.ogc-features",
        "source.wfs",
        "source.postgis",
        "source.ogr",
        "sink.geojson-file",
        "sink.quarantine",
        "sink.external-postgis"]);

    private static readonly FrozenSet<string> SyncJobProcessIds = IdSet([
        "geometry.buffer",
        "geometry.simplify",
        "geometry.project",
        "geometry.make-valid",
        "geometry.union",
        "geometry.intersect",
        "geometry.clip",
        "geometry.difference",
        "geometry.area",
        "geometry.length",
        "geometry.centroid",
        "geometry.convex-hull",
        "geometry.dissolve",
        "geometry.snap",
        "conversion.geometry-format"]);

    // This set stays empty because an advertised process that cannot run is refused instead of becoming a dead end.
    internal static readonly FrozenDictionary<string, string> UnavailableReasons =
        FrozenDictionary<string, string>.Empty;

    public static ProcessDefinition Classify(ProcessDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var processId = definition.ProcessId;
        var membershipCount = Convert.ToInt32(JobProcessIds.Contains(processId))
            + Convert.ToInt32(ProtocolOnlyProcessIds.Contains(processId))
            + Convert.ToInt32(WorkflowOnlyProcessIds.Contains(processId))
            + Convert.ToInt32(UnavailableReasons.ContainsKey(processId));
        if (membershipCount != 1)
        {
            throw new InvalidOperationException(
                $"Built-in process '{processId}' must have exactly one execution classification; found {membershipCount}.");
        }

        var kind = JobProcessIds.Contains(processId)
            ? ProcessExecutionKind.Job
            : ProtocolOnlyProcessIds.Contains(processId)
                ? ProcessExecutionKind.ProtocolOnly
                : WorkflowOnlyProcessIds.Contains(processId)
                    ? ProcessExecutionKind.WorkflowOnly
                    : ProcessExecutionKind.Unavailable;

        var entryPoints = kind switch
        {
            // A job process is reachable through the shared job runtime AND as a workflow
            // DAG node: WorkflowPackageService compiles a process node into the same
            // analysis-plan step the job runtime dispatches.
            ProcessExecutionKind.Job => ProcessEntryPoints.Job | ProcessEntryPoints.Workflow,
            ProcessExecutionKind.ProtocolOnly => ProcessEntryPoints.Protocol,
            ProcessExecutionKind.WorkflowOnly => ProcessEntryPoints.Workflow,
            _ => ProcessEntryPoints.None
        };

        var modes = kind switch
        {
            ProcessExecutionKind.Job => ProcessExecutionModes.Async
                | (SyncJobProcessIds.Contains(processId) ? ProcessExecutionModes.Sync : ProcessExecutionModes.None),
            ProcessExecutionKind.ProtocolOnly => ProcessExecutionModes.Sync,
            ProcessExecutionKind.WorkflowOnly => ProcessExecutionModes.Async,
            _ => ProcessExecutionModes.None
        };

        var configurationDependency = RoutingProcessDefinitions.Handles(processId) ? "Routing:NetworkDatasetId" : processId == "imagery.classify"
            ? "Geoprocessing:ImageryInference"
            : definition.RuntimeProfile == RuntimeProfiles.Native
                ? "runtime-profile:native"
                : null;

        var reason = kind switch
        {
            ProcessExecutionKind.ProtocolOnly =>
                "Callable only through its owning synchronous protocol endpoint; no process-job executor is registered.",
            ProcessExecutionKind.WorkflowOnly =>
                "Composable only as a workflow DAG source or sink; direct process execution is not supported.",
            ProcessExecutionKind.Unavailable => UnavailableReasons[processId],
            ProcessExecutionKind.Job when processId == "imagery.classify" =>
                "Requires a configured imagery-inference provider and endpoint.",
            ProcessExecutionKind.Job when RoutingProcessDefinitions.Handles(processId) =>
                "Requires a configured routing provider and a network dataset supporting the requested solve.",
            ProcessExecutionKind.Job when definition.RuntimeProfile == RuntimeProfiles.Native =>
                "Requires a native-worker deployment that serves the native runtime profile.",
            _ => null
        };

        return definition with
        {
            ExecutionKind = kind,
            SupportedExecutionModes = modes,
            SupportedEntryPoints = entryPoints,
            ConfigurationDependency = configurationDependency,
            ExecutionCapabilityReason = reason
        };
    }

    public static bool IsOgcCallable(ProcessDefinition definition)
        => ProcessExecutionEligibility.IsJobCallable(definition);

    public static bool IsWorkflowComposable(ProcessDefinition definition)
        => ProcessExecutionEligibility.Declares(definition, ProcessEntryPoints.Workflow);

    private static FrozenSet<string> IdSet(string[] processIds)
        => processIds.ToFrozenSet(StringComparer.Ordinal);
}
