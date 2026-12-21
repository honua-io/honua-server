// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    private static readonly HashSet<string> ComputeTierValues =
        new(ProcessValueDomains.ComputeTier, StringComparer.OrdinalIgnoreCase);

    private static void ApplyProcessSemantics(
        AnalysisPlanStep step,
        AnalyticsLimits analyticsLimits,
        List<GeoprocessingValidationFailure> violations)
    {
        if (RasterGpuRoutingPolicy.IsEligible(step.ProcessId)
            && step.Inputs.TryGetValue(RasterGpuRoutingPolicy.ComputeTierParameterName, out var computeTier)
            && !string.IsNullOrWhiteSpace(computeTier)
            && !ComputeTierValues.Contains(computeTier.Trim()))
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "INVALID_PARAMETER_VALUE",
                Message = $"Step '{step.StepId}' supplies invalid computeTier '{computeTier.Trim()}' for process '{step.ProcessId}'. Allowed values: auto, cpu, gpu.",
                FieldPath = $"steps[{step.StepId}].inputs.{RasterGpuRoutingPolicy.ComputeTierParameterName}"
            });
        }

        switch (step.ProcessId)
        {
            case "geometry.buffer":
                ValidateGeometryBufferSemantics(step, violations);
                break;
            case "surface.slope":
                ValidateSurfaceSlopeSemantics(step, violations);
                break;
            case "surface.aspect":
                ValidateSharedRasterSourceSemantics(step, violations);
                break;
            case "surface.hillshade":
                ValidateSurfaceHillshadeSemantics(step, violations);
                break;
            case "surface.rugosity-tri":
            case "surface.rugosity-tpi":
            case "surface.roughness":
                ValidateSurfaceRugositySemantics(step, violations);
                break;
            case "raster.clip":
                ValidateSharedRasterSourceSemantics(step, violations);
                break;
            case "raster.reproject":
                ValidateRasterReprojectSemantics(step, violations);
                break;
            case "raster.statistics":
                ValidateRasterStatisticsSemantics(step, violations);
                break;
            case "raster.histogram":
                ValidateRasterHistogramSemantics(step, violations);
                break;
            case "raster.zonal-statistics":
                ValidateRasterZonalStatisticsSemantics(step, violations);
                break;
            case "raster.resample":
                ValidateRasterResampleSemantics(step, violations);
                break;
            case "raster.interpolate-idw":
                ValidateRasterInterpolateIdwSemantics(step, violations);
                break;
            case "raster.interpolate-kriging":
                ValidateRasterInterpolateKrigingSemantics(step, violations);
                break;
            case "raster.mosaic":
                ValidateRasterMosaicSemantics(step, violations);
                break;
            case "imagery.classify":
                // Delegated cloud inference. Shape/semantic validation only:
                // whether a backend is actually configured is a deployment concern the
                // static validator cannot see, so an unconfigured deployment surfaces
                // the clear "no cloud inference backend is configured" message as a
                // job failure at execution. Imagery is a configuration-dependent Job
                // capability and remains directly callable.
                ValidateImageryClassifySemantics(step, violations);
                break;
            case "raster.map-algebra":
                ValidateRasterMapAlgebraSemantics(step, violations);
                break;
            case "raster.spectral-index":
                ValidateRasterSpectralIndexSemantics(step, violations);
                break;
            case "raster.reclassify":
                ValidateRasterReclassifySemantics(step, violations);
                break;
            case "proximity.euclidean-distance":
                ValidateProximityEuclideanDistanceSemantics(step, violations);
                break;
            case "proximity.euclidean-allocation":
                // Allocation shares the distance op's parameter surface:
                // 'source' (required), optional maxDistance / distUnits / values. The
                // native worker computes the nearest-source raster via the custom
                // gdal_euclidean_allocation.py step.
                ValidateProximityEuclideanDistanceSemantics(step, violations);
                break;
            case "surface.contour":
                ValidateSurfaceContourSemantics(step, violations);
                break;
            case "surface.viewshed":
                ValidateSurfaceViewshedSemantics(step, violations);
                break;
            case "conversion.polygonize":
                ValidateConversionPolygonizeSemantics(step, violations);
                break;
            case "conversion.rasterize":
                ValidateConversionRasterizeSemantics(step, violations);
                break;
            case "conversion.geometry-format":
                ValidateGeometryFormatConversionSemantics(step, violations);
                break;
            case "conversion.feature-project":
                break;
            case "conversion.raster-format":
                ValidateConversionRasterFormatSemantics(step, violations);
                break;
            case "conversion.raster-reproject":
                ValidateRasterReprojectSemantics(step, violations);
                break;
            case "pcloud.translate":
                ValidatePointCloudTranslateSemantics(step, violations);
                break;
            case "analytics.cluster":
                ValidateClusterSemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "analytics.spatial-join":
                ValidateSpatialJoinSemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "analytics.spatial-join-managed":
                ValidateManagedSpatialJoinSemantics(step, violations);
                break;
            case "enrichment.enrich":
                ValidateEnrichmentSemantics(step, violations);
                break;
            case "analytics.cluster-managed":
                ValidateManagedClusterSemantics(step, violations);
                break;
            case "analytics.buffer-aggregate-managed":
                ValidateManagedBufferAggregateSemantics(step, violations);
                break;
            case "analytics.density-managed":
                ValidateManagedDensitySemantics(step, violations);
                break;
            case "analytics.hotspot-managed":
                ValidateManagedHotSpotSemantics(step, violations);
                break;
            case "analytics.density":
                ValidateDensitySemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "analytics.buffer-aggregate":
                ValidateBufferAggregateSemantics(step, analyticsLimits, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "generalization.simplify-layer":
                ValidateSimplifyLayerSemantics(step, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "generalization.dissolve":
                ValidateDissolveSemantics(step, violations);
                ApplySharedAnalyticsFilterSemantics(step, violations);
                break;
            case "data-management.copy-features":
                ValidateCopyFeaturesSemantics(step, violations);
                break;
            case "data-management.delete-features":
                ValidateDeleteFeaturesSemantics(step, violations);
                break;
            case "data-management.calculate-field":
                ValidateCalculateFieldSemantics(step, violations);
                break;
            case "transform.attribute-rename":
                // from/to are declared-required Text; no extra enum semantics.
                break;
            case "transform.attribute-cast":
                ValidateAttributeCastSemantics(step, violations);
                break;
            case "transform.computed-field":
                ValidateComputedFieldSemantics(step, violations);
                break;
            case "transform.attribute-filter":
                ValidateAttributeFilterSemantics(step, violations);
                break;
            case "transform.spatial-filter":
                ValidateSpatialFilterSemantics(step, violations);
                break;
            case "transform.clip":
                ValidateClipTransformSemantics(step, violations);
                break;
            case "transform.dedup":
                ValidateDedupTransformSemantics(step, violations);
                break;
            case "transform.reproject":
                // fromSrid/toSrid are declared-required Srid; the type validator
                // enforces positive SRIDs. Unsupported datum-shift pairs are
                // rejected at execution time by the managed transform path.
                break;
            case "source.ogr":
                ValidateOgrSourceSemantics(step, violations);
                break;
            case "source.geojson":
                ValidateGeoJsonSourceSemantics(step, violations);
                break;
            case "source.csv":
                // 'inline' is declared-required Text; the base validator enforces it.
                break;
            case "sink.geojson-file":
            case "sink.quarantine":
                // input/path are declared-required Text; the base validator enforces them.
                break;
            case "sink.external-postgis":
                ValidateExternalPostgisSinkSemantics(step, violations);
                break;
            case "source.postgis":
                // The external-PostGIS source reuses the same secure-connection contract
                // as the sink: a registered connectionName XOR connectionId, never an
                // inline connection string. where is appended into the SELECT, so refuse
                // a predicate the read-only single-statement check would reject.
                ValidateExternalPostgisSinkSemantics(step, violations);
                ValidateExternalPostgisWhere(step, violations);
                break;
        }
    }
}
