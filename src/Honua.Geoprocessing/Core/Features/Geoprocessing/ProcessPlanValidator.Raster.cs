// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing;

internal static partial class ProcessPlanValidator
{
    private static readonly HashSet<string> RasterResamplingValues =
        new(ProcessValueDomains.RasterResampling, StringComparer.OrdinalIgnoreCase);

    // Mosaic overlap operators the native worker (GdalRasterMosaicJobExecutor) can
    // express through gdalwarp source ordering. Statistical operators are not yet
    // available and are rejected so a plan accepted here is also accepted by the
    // worker rather than failing at the CLI boundary.
    private static readonly HashSet<string> RasterMosaicOperatorValues =
        new(ProcessValueDomains.RasterMosaicOperator, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> KrigingVariogramModels =
        new(ProcessValueDomains.KrigingVariogramModel, StringComparer.OrdinalIgnoreCase);

    // gdal_calc.py --type values accepted by the calc-family executors
    // (raster.map-algebra / raster.spectral-index / raster.reclassify). Mirrors
    // GdalCalcInputs.TryNormalizeDataType so a plan accepted here is accepted by
    // the worker.
    private static readonly HashSet<string> RasterCalcDataTypeValues =
        new(ProcessValueDomains.RasterCalcDataType, StringComparer.OrdinalIgnoreCase);

    // Spectral-index presets the native worker (GdalRasterSpectralIndexJobExecutor)
    // recognizes, with the band roles each requires.
    private static readonly HashSet<string> SpectralIndexValues =
        new(ProcessValueDomains.SpectralIndex, StringComparer.OrdinalIgnoreCase);

    // imagery.classify's task token, matched case-SENSITIVELY against the cloud
    // backends' spelling (unlike every other domain here).
    private static readonly HashSet<string> ImageryClassifyTaskValues =
        new(ProcessValueDomains.ImageryClassifyTask, StringComparer.Ordinal);

    private static readonly HashSet<string> RasterZonalStatisticValues =
        new(ProcessValueDomains.RasterZonalStatistic, StringComparer.OrdinalIgnoreCase);

    private static void ValidateImageryClassifySemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // Same raster sourcing contract as the native raster family: an inline
        // base64 'source' OR a layerId/rasterId materialized at submit time.
        ValidateSharedRasterSourceSemantics(step, violations);

        if (step.Inputs.TryGetValue("task", out var task)
            && !string.IsNullOrWhiteSpace(task)
            && !ImageryClassifyTaskValues.Contains(task))
        {
            AddEnumViolation(step, "task", task, "classification, segmentation, detection", violations);
        }

        if (step.Inputs.TryGetValue("confidenceThreshold", out var thresholdRaw)
            && !string.IsNullOrWhiteSpace(thresholdRaw)
            && (!double.TryParse(thresholdRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
                || double.IsNaN(threshold) || threshold < 0d || threshold > 1d))
        {
            AddRangeViolationIfNew(step, "confidenceThreshold",
                $"expected a number between 0 and 1, got '{thresholdRaw}'", violations);
        }
    }

    private static void ValidateRasterReprojectSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);

        if (step.Inputs.TryGetValue("resampling", out var resamplingRaw)
            && !string.IsNullOrWhiteSpace(resamplingRaw)
            && !RasterResamplingValues.Contains(resamplingRaw.Trim()))
        {
            AddEnumViolation(step, "resampling", resamplingRaw, "nearestneighbor, bilinear, cubic, lanczos", violations);
        }
    }

    private static void ValidateRasterStatisticsSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);
        ValidatePositiveIntegerList(step, "bands", violations);
    }

    private static void ValidateRasterHistogramSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateRasterStatisticsSemantics(step, violations);
        RequireIntAtLeast(step, "binCount", 1, violations);
    }

    private static void ValidateRasterZonalStatisticsSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);
        RequireIntAtLeast(step, "band", 1, violations);
        ValidateEnumList(step, "statistics", RasterZonalStatisticValues, "count, sum, mean, min, max, stddev, variance", violations);
    }

    private static void ValidateRasterResampleSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidateSharedRasterSourceSemantics(step, violations);
        RequirePositiveFiniteDouble(step, "cellSize", violations);
        RequirePositiveFiniteDouble(step, "cellSizeY", violations);

        if (step.Inputs.TryGetValue("resampling", out var resamplingRaw)
            && !string.IsNullOrWhiteSpace(resamplingRaw)
            && !RasterResamplingValues.Contains(resamplingRaw.Trim()))
        {
            AddEnumViolation(step, "resampling", resamplingRaw, "nearestneighbor, bilinear, cubic, lanczos", violations);
        }
    }

    private static void ValidateRasterInterpolateIdwSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'points' is a declared-required base64 input enforced by the base
        // type-validator. The IDW tuning parameters mirror gdal_grid's invdist
        // options; range-check them so a plan accepted here is accepted by the CLI.
        RequirePositiveFiniteDouble(step, "power", violations);
        RequireNonNegativeFiniteDouble(step, "smoothing", violations);
        RequirePositiveFiniteDouble(step, "radius", violations);
        RequireIntAtLeast(step, "width", 1, violations);
        RequireIntAtLeast(step, "height", 1, violations);

        // gdal_grid -outsize requires BOTH dimensions; reject a half-specified grid up
        // front so submit-time validation matches the executor (which fails the job for
        // the same XOR), mirroring ValidateConversionRasterizeSemantics.
        var hasWidth = step.Inputs.TryGetValue("width", out var width) && !string.IsNullOrWhiteSpace(width);
        var hasHeight = step.Inputs.TryGetValue("height", out var height) && !string.IsNullOrWhiteSpace(height);
        if (hasWidth ^ hasHeight)
        {
            AddRangeViolationIfNew(step, "width", "supply both 'width' and 'height' together to set the output grid size", violations);
        }
    }

    private static void ValidateRasterInterpolateKrigingSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'points' is a declared-required base64 input enforced by the base
        // type-validator. Range-check the variogram knobs so a plan accepted here is
        // accepted by the worker's kriging solver rather than failing at execution.
        RequireNonNegativeFiniteDouble(step, "nugget", violations);
        RequirePositiveFiniteDouble(step, "sill", violations);
        RequirePositiveFiniteDouble(step, "range", violations);
        RequireIntAtLeast(step, "width", 1, violations);
        RequireIntAtLeast(step, "height", 1, violations);

        if (step.Inputs.TryGetValue("model", out var modelRaw)
            && !string.IsNullOrWhiteSpace(modelRaw)
            && !KrigingVariogramModels.Contains(modelRaw.Trim()))
        {
            AddEnumViolation(step, "model", modelRaw, "spherical, exponential, gaussian", violations);
        }

        // The sill is the TOTAL sill, so a sill below the nugget is not a variogram.
        if (TryReadOptionalFinite(step, "nugget", out var nugget)
            && TryReadOptionalFinite(step, "sill", out var sill)
            && sill < nugget)
        {
            AddRangeViolationIfNew(step, "sill", "'sill' is the total sill and must be greater than or equal to 'nugget'", violations);
        }

        // The worker grids the point extent into width×height cells and needs both;
        // reject a half-specified grid up front, mirroring the IDW path.
        var hasWidth = step.Inputs.TryGetValue("width", out var width) && !string.IsNullOrWhiteSpace(width);
        var hasHeight = step.Inputs.TryGetValue("height", out var height) && !string.IsNullOrWhiteSpace(height);
        if (hasWidth ^ hasHeight)
        {
            AddRangeViolationIfNew(step, "width", "supply both 'width' and 'height' together to set the output grid size", violations);
        }
    }

    private static void ValidateRasterMosaicSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'sources' is a declared-required input enforced by the base type-validator.
        if (step.Inputs.TryGetValue("operator", out var operatorRaw)
            && !string.IsNullOrWhiteSpace(operatorRaw)
            && !RasterMosaicOperatorValues.Contains(operatorRaw.Trim()))
        {
            AddEnumViolation(step, "operator", operatorRaw, "first, last", violations);
        }

        if (step.Inputs.TryGetValue("resampling", out var resamplingRaw)
            && !string.IsNullOrWhiteSpace(resamplingRaw)
            && !RasterResamplingValues.Contains(resamplingRaw.Trim()))
        {
            AddEnumViolation(step, "resampling", resamplingRaw, "nearestneighbor, bilinear, cubic, lanczos", violations);
        }
    }

    private static void ValidateRasterMapAlgebraSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'sources' and 'expression' are declared-required inputs enforced by the
        // base type-validator. Validate the expression against the same allow-list
        // the worker (MapAlgebraExpression) enforces, since gdal_calc.py eval()'s it.
        var bandCount = 0;
        if (step.Inputs.TryGetValue("sources", out var sourcesRaw) && !string.IsNullOrWhiteSpace(sourcesRaw))
        {
            bandCount = sourcesRaw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
            if (bandCount > 26)
            {
                AddRangeViolationIfNew(step, "sources", $"at most 26 rasters may be supplied (one per band variable A–Z), got {bandCount}", violations);
            }
        }

        if (step.Inputs.TryGetValue("expression", out var expression)
            && !string.IsNullOrWhiteSpace(expression)
            && !IsAllowedMapAlgebraExpression(expression, bandCount, out var expressionError))
        {
            AddRangeViolationIfNew(step, "expression", expressionError, violations);
        }

        ValidateCalcDataType(step, violations);
        RequireFiniteDouble(step, "noData", violations);
        ValidateCalcNoDataFitsDataType(step, violations);
    }

    private static void ValidateRasterSpectralIndexSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (!step.Inputs.TryGetValue("index", out var indexRaw) || string.IsNullOrWhiteSpace(indexRaw))
        {
            return;
        }

        var index = indexRaw.Trim();
        if (!SpectralIndexValues.Contains(index))
        {
            AddEnumViolation(step, "index", indexRaw, "NDVI, NDWI, NDBI, SAVI, EVI", violations);
            return;
        }

        // Each preset requires a specific set of band-role rasters; reject a plan
        // missing one so it does not route to the worker and fail there.
        var required = index.ToUpperInvariant() switch
        {
            "NDVI" => new[] { "nir", "red" },
            "NDWI" => new[] { "green", "nir" },
            "NDBI" => new[] { "swir", "nir" },
            "SAVI" => new[] { "nir", "red" },
            "EVI" => new[] { "nir", "red", "blue" },
            _ => [],
        };
        foreach (var role in required.Where(role => !step.Inputs.TryGetValue(role, out var roleValue) || string.IsNullOrWhiteSpace(roleValue)))
        {
            RequireConditionalParameter(step, role, $"the '{index}' index requires it", violations);
        }

        RequireDoubleInClosedRange(step, "L", 0d, 1d, "(soil factor)", violations);
        RequireFiniteDouble(step, "noData", violations);
        ValidateCalcNoDataFitsDataType(step, violations, "Float32");
    }

    private static void ValidateRasterReclassifySemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        // 'source' and 'remap' are declared-required inputs enforced by the base
        // type-validator. Validate the remap table parses to numeric entries.
        if (step.Inputs.TryGetValue("remap", out var remap)
            && !string.IsNullOrWhiteSpace(remap)
            && !IsParseableRemap(remap, out var remapError))
        {
            AddRangeViolationIfNew(step, "remap", remapError, violations);
        }

        RequireFiniteDouble(step, "defaultValue", violations);
        ValidateCalcDataType(step, violations);
        RequireFiniteDouble(step, "noData", violations);
        ValidateCalcNoDataFitsDataType(step, violations);
    }

    private static void ValidateCalcNoDataFitsDataType(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations,
        string? fixedDataType = null)
    {
        var dataType = fixedDataType;
        if (dataType is null)
        {
            if (!step.Inputs.TryGetValue("dataType", out var dataTypeRaw)
                || string.IsNullOrWhiteSpace(dataTypeRaw))
            {
                return;
            }

            dataType = dataTypeRaw.Trim();
            if (!RasterCalcDataTypeValues.Contains(dataType))
            {
                return;
            }
        }

        if (!TryReadOptionalFinite(step, "noData", out var noData)
            || CanCalcDataTypeHold(dataType, noData))
        {
            return;
        }

        AddRangeViolationIfNew(
            step,
            "noData",
            $"value '{noData.ToString("R", CultureInfo.InvariantCulture)}' cannot be represented by output dataType '{dataType}'",
            violations);
    }

    private static bool CanCalcDataTypeHold(string dataType, double value) => dataType.ToUpperInvariant() switch
    {
        "BYTE" => double.IsInteger(value) && value >= byte.MinValue && value <= byte.MaxValue,
        "INT16" => double.IsInteger(value) && value >= short.MinValue && value <= short.MaxValue,
        "UINT16" => double.IsInteger(value) && value >= ushort.MinValue && value <= ushort.MaxValue,
        "INT32" => double.IsInteger(value) && value >= int.MinValue && value <= int.MaxValue,
        "UINT32" => double.IsInteger(value) && value >= uint.MinValue && value <= uint.MaxValue,
        "FLOAT32" => float.IsFinite((float)value),
        _ => double.IsFinite(value),
    };

    private static void ValidateCalcDataType(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        if (step.Inputs.TryGetValue("dataType", out var dataType)
            && !string.IsNullOrWhiteSpace(dataType)
            && !RasterCalcDataTypeValues.Contains(dataType.Trim()))
        {
            AddEnumViolation(step, "dataType", dataType, "Byte, Int16, UInt16, Int32, UInt32, Float32, Float64", violations);
        }
    }

    private static void ValidateSharedRasterSourceSemantics(
        AnalysisPlanStep step,
        List<GeoprocessingValidationFailure> violations)
    {
        ValidatePositiveLong(step, "rasterId", violations);

        // The native worker reads a base64 'source'; the submit path can also
        // materialize 'source' from a registered catalog raster referenced by
        // 'layerId' or 'rasterId'. A plan that supplies NONE of the three
        // would route to the worker with no readable input and fail there, so the
        // catalog rejects it at submit-time validation instead. (The base required
        // loop does not enforce 'source' because it is optional.)
        var hasSource = (step.Inputs.TryGetValue("source", out var source) && !string.IsNullOrWhiteSpace(source))
            || step.RasterSources?.ContainsKey("source") == true;
        var hasLayerId = step.Inputs.TryGetValue("layerId", out var layerId) && !string.IsNullOrWhiteSpace(layerId);
        var hasRasterId = step.Inputs.TryGetValue("rasterId", out var rasterId) && !string.IsNullOrWhiteSpace(rasterId);
        if (!hasSource && !hasLayerId && !hasRasterId)
        {
            violations.Add(new GeoprocessingValidationFailure
            {
                Code = "MISSING_REQUIRED_PARAMETER",
                Message = $"Step '{step.StepId}' requires an inline 'source' raster or a 'layerId'/'rasterId' that resolves to a registered catalog raster for process '{step.ProcessId}'.",
                FieldPath = $"steps[{step.StepId}].inputs.source"
            });
        }
    }
}
