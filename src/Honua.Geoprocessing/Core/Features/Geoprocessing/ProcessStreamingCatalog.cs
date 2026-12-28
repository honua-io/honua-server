// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static class ProcessStreamingCatalog
{
    internal const int DefaultBoundedFeatures = 500_000;
    internal const long DefaultBoundedBytes = 128L * 1024L * 1024L;

    public static ProcessStreamingContract? FindContract(string processId)
        => string.IsNullOrWhiteSpace(processId)
            ? null
            : Contracts.GetValueOrDefault(processId);

    public static ProcessStreamingContract GetContract(string processId)
        => FindContract(processId)
            ?? throw new KeyNotFoundException($"No streaming contract is declared for process '{processId}'.");

    public static IReadOnlyDictionary<string, ProcessStreamingContract> ListContracts() => Contracts;

    public static (int MaxFeatures, long MaxBytes, string Reason) ResolveEffectiveBounds(
        string processId,
        GeoprocessingExecutorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var contract = FindContract(processId)
            ?? ProcessStreamingContract.Bounded(
                DefaultBoundedFeatures,
                DefaultBoundedBytes,
                "Process materializes input features in memory.");

        var maxFeatures = contract.MaxMaterializedFeatures is > 0 and var declaredFeatures
            ? Math.Min(declaredFeatures, options.MaxBoundedMaterializationFeatures)
            : options.MaxBoundedMaterializationFeatures;
        var maxBytes = contract.MaxMaterializedBytes is > 0 and var declaredBytes
            ? Math.Min(declaredBytes, options.MaxBoundedMaterializationBytes)
            : options.MaxBoundedMaterializationBytes;
        var reason = contract.MaterializationReason ?? "Operation requires in-memory materialization.";

        return (maxFeatures, maxBytes, reason);
    }

    private static FrozenDictionary<string, ProcessStreamingContract> BuildContracts()
    {
        var map = new Dictionary<string, ProcessStreamingContract>(StringComparer.Ordinal);
        RegisterAll(map, StreamingProcessIds, ProcessStreamingContract.Streaming);
        RegisterAll(map, NonVectorProcessIds, ProcessStreamingContract.NonVector);
        RegisterBounded(map, BoundedMaterializationSpecs);
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void RegisterAll(
        Dictionary<string, ProcessStreamingContract> map,
        string[] processIds,
        ProcessStreamingContract contract)
    {
        foreach (var processId in processIds)
        {
            map.Add(processId, contract);
        }
    }

    private static void RegisterBounded(
        Dictionary<string, ProcessStreamingContract> map,
        (string ProcessId, string Reason)[] specs)
    {
        foreach (var (processId, reason) in specs)
        {
            map.Add(processId, ProcessStreamingContract.Bounded(DefaultBoundedFeatures, DefaultBoundedBytes, reason));
        }
    }

    private static readonly string[] StreamingProcessIds =
    [
        "source.geojson",
        "source.csv",
        "source.honua-layer",
        Execution.RemoteSourceExecutor.FeatureServiceSourceId,
        "source.ogc-features",
        "source.wfs",
        "source.postgis",
        "source.ogr",
        "transform.attribute-rename",
        "transform.attribute-cast",
        "transform.computed-field",
        "transform.attribute-filter",
        "transform.spatial-filter",
        "transform.clip",
        "transform.dedup",
        "transform.reproject",
        "sink.geojson-file",
        "sink.quarantine",
        "sink.honua-layer",
        "sink.external-postgis",
        "data-management.copy-features",
    ];

    private static readonly (string ProcessId, string Reason)[] BoundedMaterializationSpecs =
    [
        ("transform.attribute-join", "Builds an in-memory hash table over the join input before probing."),
        ("transform.aggregate", "Groups all features in memory to compute aggregate statistics and dissolved geometry."),
        ("transform.pivot", "Collects distinct pivot keys and full grouped rows in memory before emitting output."),
        ("transform.unpivot", "Materializes input schema and rows to expand unpivoted columns."),
        ("analytics.spatial-join-managed", "Builds an in-memory STRtree spatial index over join features."),
        ("analytics.spatial-join", "Materializes bounded layer subsets for indexed spatial join evaluation."),
        ("analytics.buffer-aggregate-managed", "Buffers and spatially indexes all input features in memory."),
        ("analytics.buffer-aggregate", "Materializes bounded layer features for buffer aggregation."),
        ("analytics.cluster-managed", "Requires full feature coordinates in memory for spatial clustering."),
        ("analytics.cluster", "Evaluates bounded spatial clusters in memory."),
        ("analytics.density-managed", "Requires all input points in memory to compute kernel/grid density."),
        ("analytics.density", "Evaluates bounded density surfaces over materialized input features."),
        ("analytics.hotspot-managed", "Builds global spatial weight neighborhoods in memory for Getis-Ord Gi*."),
        ("overlay.clip", "Loads input and clip geometries into memory for topological clipping."),
        ("overlay.intersect", "Builds a spatial index over both overlay layers for intersection."),
        ("overlay.union", "Computes full-layer planar union across both input feature sets in memory."),
        ("overlay.erase", "Unions erase geometries in memory before differencing input features."),
        ("overlay.merge", "Aligns schemas and merges both input collections in memory."),
        ("overlay.split", "Indexes split zones in memory to partition input features."),
        ("proximity.near", "Builds an in-memory spatial index over candidate near features."),
        ("proximity.near-table", "Builds an in-memory spatial index to enumerate candidate pairs."),
        ("statistics.summarize", "Materializes grouped feature statistics across all input rows."),
        ("statistics.frequency", "Accumulates grouped frequency tables over all input rows."),
        ("statistics.calculate", "Materializes input rows for summary statistics calculation."),
        ("data-management.append", "Materializes target and appended feature sets for schema alignment."),
        ("generalization.dissolve", "Groups and unions geometries across the layer in memory."),
        ("generalization.simplify-layer", "Materializes bounded layer geometries for simplification."),
        ("conversion.feature-project", "Materializes bounded layer geometries for projection."),
        ("enrichment.enrich", "Materializes input features and enrichment join attributes in memory."),
        ("geometry.buffer", "Operates on bounded inline geometry payloads in memory."),
        ("geometry.simplify", "Operates on bounded inline geometry payloads in memory."),
        ("geometry.project", "Operates on bounded inline geometry payloads in memory."),
        ("geometry.make-valid", "Operates on bounded inline geometry payloads in memory."),
        ("geometry.union", "Computes cascaded union over bounded inline geometries in memory."),
        ("geometry.intersect", "Computes intersection over bounded inline geometries in memory."),
        ("geometry.clip", "Computes clip over bounded inline geometries in memory."),
        ("geometry.difference", "Computes difference over bounded inline geometries in memory."),
        ("geometry.area", "Measures bounded inline geometries in memory."),
        ("geometry.length", "Measures bounded inline geometries in memory."),
        ("geometry.centroid", "Computes centroids over bounded inline geometries in memory."),
        ("geometry.convex-hull", "Computes convex hull across all bounded inline coordinates in memory."),
        ("geometry.dissolve", "Computes topology dissolve across bounded inline geometries in memory."),
        ("geometry.snap", "Computes vertex snapping across bounded inline geometries in memory."),
        ("conversion.geometry-format", "Converts bounded inline geometry payloads in memory."),
    ];

    private static readonly string[] NonVectorProcessIds =
    [
        "routing.closest-facilities",
        "routing.od-cost-matrix",
        "routing.location-allocation",
        .. ProcessExecutionCapabilityCatalog.NonVectorJobProcessIds,
        "data-management.delete-features",
        "data-management.calculate-field",
    ];

    private static readonly FrozenDictionary<string, ProcessStreamingContract> Contracts = BuildContracts();
}
