// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Geometries;
using Honua.Protocols.GeoServices.ImageServer.Models;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal readonly record struct RasterFunctionPlan(
    int ChainDepth,
    string[] ExecutedFunctions,
    string OutputPixelType);

internal readonly record struct RenderingRuleMapping(
    bool Supported,
    RasterStretch? Stretch,
    RasterColormap? Colormap,
    RasterClipRegion? ClipRegion,
    int[]? Bands,
    RasterBandArithmetic? BandArithmetic,
    RasterTerrainFunction? Terrain,
    string? Reason,
    bool IsNotImplemented)
{
    public static RenderingRuleMapping Executable(
        RasterStretch? stretch,
        RasterColormap? colormap = null,
        RasterClipRegion? clipRegion = null,
        int[]? bands = null,
        RasterBandArithmetic? bandArithmetic = null,
        RasterTerrainFunction? terrain = null)
        => new(true, stretch, colormap, clipRegion, bands, bandArithmetic, terrain, null, false);

    public static RenderingRuleMapping Invalid(string reason)
        => new(false, null, null, null, null, null, null, reason, false);

    public static RenderingRuleMapping NotImplemented(string reason)
        => new(false, null, null, null, null, null, null, reason, true);
}

internal sealed class ImageServerRasterFunctionException : Exception
{
    public ImageServerRasterFunctionException(string message)
        : base(message)
    {
    }
}

internal readonly record struct RasterFunctionDescriptor(string Name, string Description);

internal sealed class ImageServerRasterFunctionPlanner
{
    public const int MaxChainDepth = 8;

    internal static readonly RasterFunctionDescriptor[] SupportedFunctionDescriptors =
    [
        new("Identity", "Passes the source raster through unchanged."),
        new("Stretch", "Applies a stretch (esriRasterStretchType) to enhance contrast."),
        new("Colormap", "Maps single-band pixel values to RGBA using explicit [value, r, g, b] stops, a named ColorrampName, or an inline algorithmic/multipart Colorramp object."),
        new("Clip", "Clips the raster to a clipping geometry or extent."),
        new("ExtractBand", "Selects and reorders output bands by 0-based band index (BandIds)."),
        new("BandArithmetic", "Derives an analytic band from two source bands: Method 1 (NDVI), 2 (SAVI) or 18 (NDWI), with 1-based BandIndexes such as \"4 3\"."),
        new("Hillshade", "Computes shaded relief from elevation using sun azimuth, altitude, and z-factor."),
        new("Slope", "Computes terrain slope from elevation in degrees or percent rise."),
        new("Aspect", "Computes terrain aspect (downslope compass direction) from elevation."),
    ];

    internal static readonly HashSet<string> SupportedFunctions = new(
        SupportedFunctionDescriptors.Select(static d => d.Name),
        StringComparer.OrdinalIgnoreCase);

    private static readonly string SupportedFunctionsText =
        string.Join(", ", SupportedFunctionDescriptors.Select(static d => d.Name)) + ".";

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Retains the instance API used by dependency-injected consumers.")]
    public RasterFunctionPlan Plan(RasterFunctionDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (string.IsNullOrWhiteSpace(document.RasterFunction))
        {
            throw new ImageServerRasterFunctionException("rasterFunction is required.");
        }

        var executed = new List<string>(MaxChainDepth);
        var depth = Walk(document, executed, 1);
        var outputPixelType = !string.IsNullOrWhiteSpace(document.OutputPixelType)
            ? document.OutputPixelType
            : InferOutputPixelType(executed);

        return new RasterFunctionPlan(depth, executed.ToArray(), outputPixelType);
    }

    private static int Walk(RasterFunctionDocument document, List<string> executed, int currentDepth)
    {
        if (currentDepth > MaxChainDepth)
        {
            throw new ImageServerRasterFunctionException(
                $"Raster function chain exceeds the maximum depth of {MaxChainDepth}.");
        }

        if (!SupportedFunctions.Contains(document.RasterFunction))
        {
            throw new ImageServerRasterFunctionException(
                $"Unsupported raster function '{document.RasterFunction}'. Supported functions: {SupportedFunctionsText}");
        }

        executed.Add(document.RasterFunction);

        // Validate even when the arguments bag is empty so that required keys
        // (Stretch.StretchType, Clip.ClippingGeometry/Extent) are still enforced.
        var arguments = document.RasterFunctionArguments ?? new Dictionary<string, object?>();
        ValidateArguments(document.RasterFunction, arguments);

        if (arguments.Count == 0)
        {
            return currentDepth;
        }

        // GSR raster function chains nest by passing another function document
        // through the "Raster" or "Raster2" argument. The MVP only walks "Raster".
        if (TryGetNestedFunction(arguments, "Raster", out var nested))
        {
            return Walk(nested, executed, currentDepth + 1);
        }

        return currentDepth;
    }

    private static void ValidateArguments(string function, Dictionary<string, object?> arguments)
    {
        switch (function.ToUpperInvariant())
        {
            case "STRETCH":
                ValidateStretchArguments(arguments);
                break;
            case "CLIP":
                ValidateClipArguments(arguments);
                break;
            case "EXTRACTBAND":
                ValidateExtractBandArguments(arguments);
                break;
            case "BANDARITHMETIC":
                ValidateBandArithmeticArguments(arguments);
                break;
            case "IDENTITY":
            case "COLORMAP":
            case "HILLSHADE":
            case "SLOPE":
            case "ASPECT":
                // Identity has no required arguments beyond the optional Raster nesting;
                // Colormap validation is enforced on the executable mapping path; the terrain
                // functions accept optional numeric arguments with vetted defaults.
                break;
        }
    }

    private static void ValidateExtractBandArguments(Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("BandIds") && !arguments.ContainsKey("BandIDs") && !arguments.ContainsKey("BandNames"))
        {
            throw new ImageServerRasterFunctionException(
                "ExtractBand raster function requires a BandIds or BandNames argument.");
        }
    }

    private static void ValidateBandArithmeticArguments(Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("BandIndexes") && !arguments.ContainsKey("BandIDs") && !arguments.ContainsKey("BandIds"))
        {
            throw new ImageServerRasterFunctionException(
                "BandArithmetic raster function requires a BandIndexes (or BandIds) argument.");
        }
    }

    private static void ValidateStretchArguments(Dictionary<string, object?> arguments)
    {
        if (!arguments.TryGetValue("StretchType", out var stretchType) || stretchType is null)
        {
            throw new ImageServerRasterFunctionException("Stretch raster function requires a StretchType argument.");
        }

        // GSR encodes StretchType as the integer esriRasterStretchType value
        // (3=StandardDeviations, 5=MinimumMaximum, 6=PercentMinimumMaximum, etc.).
        if (stretchType is JsonElement json && json.ValueKind == JsonValueKind.Number)
        {
            return;
        }

        if (stretchType is int or long)
        {
            return;
        }

        if (stretchType is string s && int.TryParse(s, out _))
        {
            return;
        }

        throw new ImageServerRasterFunctionException(
            "Stretch StretchType must be an integer matching an Esri esriRasterStretchType value.");
    }

    private static void ValidateClipArguments(Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("ClippingGeometry") && !arguments.ContainsKey("Extent"))
        {
            throw new ImageServerRasterFunctionException(
                "Clip raster function requires either ClippingGeometry or Extent.");
        }
    }

    private static bool TryGetNestedFunction(
        Dictionary<string, object?> arguments,
        string key,
        out RasterFunctionDocument document)
    {
        document = null!;

        if (!arguments.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        // Source-generated JSON delivers nested function chains as JsonElement objects.
        if (raw is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            try
            {
                var json = element.GetRawText();
                var nested = JsonSerializer.Deserialize(json, ImageServerJsonContext.Default.RasterFunctionDocument);
                if (nested is null)
                {
                    return false;
                }

                document = nested;
                return true;
            }
            catch (JsonException)
            {
                throw new ImageServerRasterFunctionException(
                    $"Nested raster function under '{key}' is not a valid raster function document.");
            }
        }

        return false;
    }

    private static string InferOutputPixelType(List<string> executed)
    {
        // Stretch always produces an 8-bit unsigned output by GSR convention.
        for (var i = 0; i < executed.Count; i++)
        {
            if (string.Equals(executed[i], "Stretch", StringComparison.OrdinalIgnoreCase))
            {
                return "U8";
            }
        }
        return "F32";
    }

    // GSR esriRasterStretchType integer values for the StretchType the service executes.
    private const int StretchTypeNone = 0;
    private const int StretchTypeStandardDeviation = 3;
    private const int StretchTypeMinMax = 5;
    private const int StretchTypePercentClip = 6;

    public static RenderingRuleMapping MapRenderingRule(RasterFunctionDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        RasterStretch? stretch = null;
        RasterColormap? colormap = null;
        RasterClipRegion? clipRegion = null;
        int[]? bands = null;
        RasterBandArithmetic? bandArithmetic = null;
        RasterTerrainFunction? terrain = null;
        // Set when a single-band terrain function sits inside an ExtractBand whose
        // indexes have not yet been bound to a source selection. Those indexes
        // address the terrain output, not the next inner ExtractBand.
        string? singleBandConsumer = null;
        var current = document;
        for (var depth = 1; ; depth++)
        {
            if (depth > MaxChainDepth)
            {
                return RenderingRuleMapping.Invalid(
                    $"Raster function chain exceeds the maximum depth of {MaxChainDepth}.");
            }

            if (string.IsNullOrWhiteSpace(current.RasterFunction))
            {
                return RenderingRuleMapping.Invalid("rasterFunction is required.");
            }

            var arguments = current.RasterFunctionArguments ?? new Dictionary<string, object?>();

            if (string.Equals(current.RasterFunction, "Stretch", StringComparison.OrdinalIgnoreCase))
            {
                var mapping = MapStretchArguments(arguments);
                if (!mapping.Supported)
                {
                    return mapping;
                }

                // The walk visits the outer function first, and an outer Stretch supersedes an inner one.
                stretch ??= mapping.Stretch;
            }
            else if (string.Equals(current.RasterFunction, "Colormap", StringComparison.OrdinalIgnoreCase))
            {
                var mapping = MapColormapArguments(arguments);
                if (!mapping.Supported)
                {
                    return mapping;
                }

                colormap ??= mapping.Colormap;
            }
            else if (string.Equals(current.RasterFunction, "Clip", StringComparison.OrdinalIgnoreCase))
            {
                var mapping = MapClipArguments(arguments);
                if (!mapping.Supported || NestsAnother(clipRegion, mapping.ClipRegion))
                {
                    return RefusalOf(mapping, "Clip");
                }

                clipRegion ??= mapping.ClipRegion;
            }
            else if (string.Equals(current.RasterFunction, "ExtractBand", StringComparison.OrdinalIgnoreCase))
            {
                var mapping = MapExtractBandArguments(arguments);
                if (!mapping.Supported)
                {
                    return mapping;
                }

                // The walk visits the outer function first. Its BandIds are positions in
                // the inner function's output, not a replacement source selection.
                // A Hillshade, Slope, or Aspect between the two selections emits one
                // band, so the outer indexes address that output and the inner
                // selection stays the terrain function's input.
                if (mapping.Bands is { } selected)
                {
                    if (bands is null)
                    {
                        bands = selected;
                    }
                    else if (singleBandConsumer is not null)
                    {
                        for (var i = 0; i < bands.Length; i++)
                        {
                            if (bands[i] != 1)
                            {
                                var index = (bands[i] - 1).ToString(CultureInfo.InvariantCulture);
                                return RenderingRuleMapping.Invalid(
                                    $"ExtractBand selection index {index} is outside the 1 band produced by the inner {singleBandConsumer}.");
                            }
                        }

                        bands = selected;
                        singleBandConsumer = null;
                    }
                    else if (!TryComposeExtractBandSelection(bands, selected, out var composed, out var reason))
                    {
                        return RenderingRuleMapping.Invalid(reason);
                    }
                    else
                    {
                        bands = composed;
                    }
                }
            }
            else if (string.Equals(current.RasterFunction, "BandArithmetic", StringComparison.OrdinalIgnoreCase))
            {
                var mapping = MapBandArithmeticArguments(arguments);
                if (!mapping.Supported || NestsAnother(bandArithmetic, mapping.BandArithmetic))
                {
                    return RefusalOf(mapping, "BandArithmetic");
                }

                bandArithmetic ??= mapping.BandArithmetic;
            }
            else if (string.Equals(current.RasterFunction, "Hillshade", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(current.RasterFunction, "Slope", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(current.RasterFunction, "Aspect", StringComparison.OrdinalIgnoreCase))
            {
                var mapping = MapTerrainArguments(current.RasterFunction, arguments);
                if (!mapping.Supported || NestsAnother(terrain, mapping.Terrain))
                {
                    return RefusalOf(mapping, "terrain (Hillshade/Slope/Aspect)");
                }

                terrain ??= mapping.Terrain;
                if (bands is not null)
                {
                    singleBandConsumer = current.RasterFunction;
                }
            }
            else if (!string.Equals(current.RasterFunction, "Identity", StringComparison.OrdinalIgnoreCase))
            {
                return RenderingRuleMapping.Invalid(
                    $"Unsupported raster function '{current.RasterFunction}'. Supported functions: {SupportedFunctionsText}");
            }

            RasterFunctionDocument nested;
            try
            {
                if (!TryGetNestedFunction(arguments, "Raster", out nested))
                {
                    break;
                }
            }
            catch (ImageServerRasterFunctionException ex)
            {
                return RenderingRuleMapping.Invalid(ex.Message);
            }

            current = nested;
        }

        // Band arithmetic and terrain both reshape the band layout to a single analytic band, so
        // they cannot be composed in one chain without an ambiguous result.
        if (bandArithmetic is not null && terrain is not null)
        {
            return RenderingRuleMapping.Invalid(
                "A renderingRule cannot combine BandArithmetic with a terrain function (Hillshade/Slope/Aspect).");
        }

        return RenderingRuleMapping.Executable(stretch, colormap, clipRegion, bands, bandArithmetic, terrain);
    }

    private static bool NestsAnother(object? outerFunction, object? innerFunction)
        => outerFunction is not null && innerFunction is not null;

    private static RenderingRuleMapping RefusalOf(RenderingRuleMapping mapping, string function)
        => mapping.Supported
            ? RenderingRuleMapping.NotImplemented(
                $"A renderingRule that nests one {function} function inside another is not implemented.")
            : mapping;

    // Translates a Hillshade/Slope/Aspect raster function into the canonical
    // RasterTerrainFunction. GSR encodes hillshade illumination as Azimuth/Altitude and a
    // ZFactor; the elevation band is taken from BandId (0-based) when supplied, defaulting to
    // band 1. The numeric arguments are validated against the same ranges the store enforces so
    // an out-of-range value surfaces a clean 400 rather than aborting the PostGIS function.
    private static RenderingRuleMapping MapTerrainArguments(string function, Dictionary<string, object?> arguments)
    {
        var method = function.ToUpperInvariant() switch
        {
            "HILLSHADE" => RasterTerrainMethod.Hillshade,
            "SLOPE" => RasterTerrainMethod.Slope,
            "ASPECT" => RasterTerrainMethod.Aspect,
            _ => RasterTerrainMethod.Hillshade,
        };

        var band = 1;
        if (TryGetInt(arguments, "BandId", out var zeroBasedBand) || TryGetInt(arguments, "BandIndex", out zeroBasedBand))
        {
            if (zeroBasedBand < 0 || zeroBasedBand == int.MaxValue)
            {
                return RenderingRuleMapping.Invalid($"{function} BandId must be a valid non-negative band index.");
            }

            band = zeroBasedBand + 1;
        }

        var terrain = new RasterTerrainFunction { Method = method, Band = band };

        if (TryGetDouble(arguments, "ZFactor", out var zFactor))
        {
            if (!double.IsFinite(zFactor) || zFactor <= 0)
            {
                return RenderingRuleMapping.Invalid($"{function} ZFactor must be a finite number greater than zero.");
            }

            terrain = terrain with { ZFactor = zFactor };
        }

        if (method == RasterTerrainMethod.Hillshade)
        {
            if (TryGetDouble(arguments, "Azimuth", out var azimuth))
            {
                if (!double.IsFinite(azimuth) || azimuth < 0 || azimuth > 360)
                {
                    return RenderingRuleMapping.Invalid("Hillshade Azimuth must be between 0 and 360 degrees.");
                }

                terrain = terrain with { AzimuthDegrees = azimuth };
            }

            if (TryGetDouble(arguments, "Altitude", out var altitude))
            {
                if (!double.IsFinite(altitude) || altitude < 0 || altitude > 90)
                {
                    return RenderingRuleMapping.Invalid("Hillshade Altitude must be between 0 and 90 degrees.");
                }

                terrain = terrain with { AltitudeDegrees = altitude };
            }
        }

        return RenderingRuleMapping.Executable(null, null, null, null, null, terrain);
    }

    // GSR BandArithmetic Method values for the supported indices.
    private const int BandArithmeticMethodNdvi = 1;
    private const int BandArithmeticMethodSavi = 2;
    private const int BandArithmeticMethodNdwi = 18;

    // The store's SAVI formula is fixed at this soil-brightness factor.
    private const double SaviSoilFactor = 0.5;

    private const string BandIndexesFormat =
        "a space-delimited string of 1-based band numbers: \"NIR Red\" for NDVI, \"NIR Red L\" for SAVI, \"NIR Green\" for NDWI";

    // BandArithmetic derives a single analytic band from two source bands. Each supported method maps to
    // a vetted hardcoded formula in the store; other GSR methods surface a clean not-implemented result.
    private static RenderingRuleMapping MapBandArithmeticArguments(Dictionary<string, object?> arguments)
    {
        // Default to NDVI when omitted so a bare BandArithmetic with band indices behaves as the
        // common vegetation-index request.
        var method = BandArithmeticMethodNdvi;
        if (TryGetInt(arguments, "Method", out var parsedMethod))
        {
            method = parsedMethod;
        }

        RasterBandArithmeticMethod resolvedMethod;
        switch (method)
        {
            case BandArithmeticMethodNdvi:
                resolvedMethod = RasterBandArithmeticMethod.Ndvi;
                break;
            case BandArithmeticMethodSavi:
                resolvedMethod = RasterBandArithmeticMethod.Savi;
                break;
            case BandArithmeticMethodNdwi:
                resolvedMethod = RasterBandArithmeticMethod.Ndwi;
                break;
            default:
                return RenderingRuleMapping.NotImplemented(
                    $"BandArithmetic Method {method.ToString(CultureInfo.InvariantCulture)} is not implemented on this service. Supported methods: NDVI (1), SAVI (2), NDWI (18).");
        }

        if (!TryGetBandArithmeticIndexes(arguments, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return RenderingRuleMapping.Invalid($"BandArithmetic BandIndexes must be {BandIndexesFormat}.");
        }

        var tokens = element.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (resolvedMethod == RasterBandArithmeticMethod.Savi && tokens.Length == 3)
        {
            if (!double.TryParse(tokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var soilFactor) || !double.IsFinite(soilFactor))
            {
                return RenderingRuleMapping.Invalid("BandArithmetic SAVI L must be a finite number.");
            }

            if (Math.Abs(soilFactor - SaviSoilFactor) > double.Epsilon)
            {
                return RenderingRuleMapping.NotImplemented("BandArithmetic SAVI is implemented for L = 0.5 only.");
            }

            tokens = tokens[..2];
        }

        if (tokens.Length != 2)
        {
            return RenderingRuleMapping.Invalid(
                $"BandArithmetic requires exactly two band numbers. BandIndexes must be {BandIndexesFormat}.");
        }

        if (ParseBandNumber(tokens[0]) is not { } nearInfraredBand || ParseBandNumber(tokens[1]) is not { } visibleBand)
        {
            return RenderingRuleMapping.Invalid("BandArithmetic BandIndexes entries must be whole band numbers of 1 or more.");
        }

        // The store reads InfraredBand as the first operand and VisibleBand as the second. NDWI is
        // (Green - NIR) / (Green + NIR), so its green band is the first operand.
        var bandArithmetic = resolvedMethod == RasterBandArithmeticMethod.Ndwi
            ? new RasterBandArithmetic { InfraredBand = visibleBand, VisibleBand = nearInfraredBand, Method = resolvedMethod }
            : new RasterBandArithmetic { InfraredBand = nearInfraredBand, VisibleBand = visibleBand, Method = resolvedMethod };

        return RenderingRuleMapping.Executable(null, null, null, null, bandArithmetic);
    }

    private static int? ParseBandNumber(string token)
        => int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var band) && band >= 1 ? band : null;

    private static bool TryGetBandArithmeticIndexes(Dictionary<string, object?> arguments, out JsonElement element)
    {
        element = default;
        if ((arguments.TryGetValue("BandIndexes", out var raw) ||
             arguments.TryGetValue("BandIDs", out raw) ||
             arguments.TryGetValue("BandIds", out raw)) &&
            raw is JsonElement json)
        {
            element = json;
            return true;
        }

        return false;
    }

    // ExtractBand selects/reorders the output bands. GSR encodes the selection as a
    // BandIds array of 0-based band indices; the canonical raster pipeline uses 1-based
    // indices, so each index is shifted by one before being threaded onto RasterQuery.Bands.
    // Selection by BandNames (string band labels) is recognized but not executable because
    // the catalog does not carry per-band names, so it surfaces a clean not-implemented result.
    private static RenderingRuleMapping MapExtractBandArguments(Dictionary<string, object?> arguments)
    {
        if (!TryGetBandIdsElement(arguments, out var element))
        {
            if (arguments.ContainsKey("BandNames"))
            {
                return RenderingRuleMapping.NotImplemented(
                    "ExtractBand by BandNames is not implemented; supply a BandIds array of 0-based band indices.");
            }

            return RenderingRuleMapping.Invalid(
                "ExtractBand raster function requires a BandIds array of 0-based band indices.");
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
        {
            return RenderingRuleMapping.Invalid("ExtractBand BandIds must be a non-empty array of 0-based band indices.");
        }

        if (element.GetArrayLength() > ImageServerRequestLimits.MaxBandIds)
        {
            return RenderingRuleMapping.Invalid(
                $"ExtractBand BandIds may list at most {ImageServerRequestLimits.MaxBandIds} bands.");
        }

        var bands = new List<int>(element.GetArrayLength());
        foreach (var entry in element.EnumerateArray())
        {
            // int.MaxValue has no 1-based store band: shifting it would wrap negative.
            if (entry.ValueKind != JsonValueKind.Number || !entry.TryGetInt32(out var zeroBased) || zeroBased is < 0 or int.MaxValue)
            {
                return RenderingRuleMapping.Invalid("ExtractBand BandIds entries must be non-negative integers.");
            }

            bands.Add(zeroBased + 1);
        }

        return RenderingRuleMapping.Executable(null, null, null, bands.ToArray());
    }

    // outerOneBasedIndexes addresses the inner selection. Index 1 is the first
    // band that selection emits, which may itself be a reordered source band.
    private static bool TryComposeExtractBandSelection(
        int[] outerOneBasedIndexes,
        int[] innerOneBasedBands,
        out int[] composed,
        out string reason)
    {
        composed = new int[outerOneBasedIndexes.Length];
        for (var i = 0; i < outerOneBasedIndexes.Length; i++)
        {
            var position = outerOneBasedIndexes[i];
            if (position < 1 || position > innerOneBasedBands.Length)
            {
                composed = [];
                reason =
                    $"ExtractBand selection index {(position - 1).ToString(CultureInfo.InvariantCulture)} is outside the {innerOneBasedBands.Length.ToString(CultureInfo.InvariantCulture)} band(s) produced by the inner ExtractBand.";
                return false;
            }

            composed[i] = innerOneBasedBands[position - 1];
        }

        reason = string.Empty;
        return true;
    }

    private static bool TryGetBandIdsElement(Dictionary<string, object?> arguments, out JsonElement element)
    {
        element = default;
        if ((arguments.TryGetValue("BandIds", out var raw) || arguments.TryGetValue("BandIDs", out raw)) &&
            raw is JsonElement json)
        {
            element = json;
            return true;
        }

        return false;
    }

    private static RenderingRuleMapping MapClipArguments(Dictionary<string, object?> arguments)
    {
        // GSR esriRasterClippingType: 1 (esriRasterClippingOutside, the default) keeps
        // pixels inside the geometry. 2 (esriRasterClippingInside) keeps pixels outside
        // the geometry. ClipType is the same value under the alternate argument name.
        // Any other value, including 0, is rejected.
        var inverted = false;
        if (TryGetInt(arguments, "ClippingType", out var clippingType) ||
            TryGetInt(arguments, "ClipType", out clippingType))
        {
            if (clippingType == 2)
            {
                inverted = true;
            }
            else if (clippingType != 1)
            {
                return RenderingRuleMapping.Invalid(
                    $"Clip ClippingType {clippingType.ToString(CultureInfo.InvariantCulture)} is not a valid esriRasterClippingType. Supported: 1 (keep inside), 2 (keep outside).");
            }
        }

        JsonElement geometry;
        if (arguments.TryGetValue("ClippingGeometry", out var rawGeometry) && rawGeometry is JsonElement geometryElement)
        {
            geometry = geometryElement;
        }
        else if (arguments.TryGetValue("Extent", out var rawExtent) && rawExtent is JsonElement extentElement)
        {
            geometry = extentElement;
        }
        else
        {
            return RenderingRuleMapping.Invalid("Clip raster function requires a ClippingGeometry or Extent argument.");
        }

        if (!TryBuildClipRegion(geometry, inverted, out var region))
        {
            return RenderingRuleMapping.Invalid("Clip geometry must be an Esri envelope or polygon.");
        }

        return RenderingRuleMapping.Executable(null, null, region);
    }

    private static bool TryBuildClipRegion(JsonElement geometry, bool inverted, out RasterClipRegion region)
    {
        region = default;
        if (geometry.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        int? srid = null;
        if (geometry.TryGetProperty("spatialReference", out var sr) && sr.ValueKind == JsonValueKind.Object &&
            ((sr.TryGetProperty("latestWkid", out var latest) && latest.ValueKind == JsonValueKind.Number && latest.TryGetInt32(out var latestWkid))
                || (sr.TryGetProperty("wkid", out var wkid) && wkid.ValueKind == JsonValueKind.Number && wkid.TryGetInt32(out latestWkid))))
        {
            srid = latestWkid;
        }

        NetTopologySuite.Geometries.Geometry? nts = null;
        if (geometry.TryGetProperty("rings", out var rings) && rings.ValueKind == JsonValueKind.Array)
        {
            nts = TryBuildPolygon(rings);
        }
        else if (geometry.TryGetProperty("xmin", out _))
        {
            nts = TryBuildEnvelope(geometry);
        }

        if (nts is null)
        {
            return false;
        }

        region = new RasterClipRegion
        {
            Geometry = new GeometryWkbWriter().Write(nts),
            Srid = srid,
            Inverted = inverted,
        };
        return true;
    }

    private static NetTopologySuite.Geometries.Geometry? TryBuildEnvelope(JsonElement element)
    {
        if (!TryGetDoubleProperty(element, "xmin", out var xmin) ||
            !TryGetDoubleProperty(element, "ymin", out var ymin) ||
            !TryGetDoubleProperty(element, "xmax", out var xmax) ||
            !TryGetDoubleProperty(element, "ymax", out var ymax))
        {
            return null;
        }

        return new NetTopologySuite.Geometries.GeometryFactory().ToGeometry(
            new NetTopologySuite.Geometries.Envelope(xmin, xmax, ymin, ymax));
    }

    private static NetTopologySuite.Geometries.Polygon? TryBuildPolygon(JsonElement rings)
    {
        if (rings.GetArrayLength() == 0)
        {
            return null;
        }

        var factory = new NetTopologySuite.Geometries.GeometryFactory();
        var linearRings = new List<NetTopologySuite.Geometries.LinearRing>();
        foreach (var ring in rings.EnumerateArray())
        {
            if (ring.ValueKind != JsonValueKind.Array || ring.GetArrayLength() < 4)
            {
                return null;
            }

            var coordinates = new List<NetTopologySuite.Geometries.Coordinate>(ring.GetArrayLength());
            foreach (var point in ring.EnumerateArray())
            {
                if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() < 2 ||
                    point[0].ValueKind != JsonValueKind.Number || point[1].ValueKind != JsonValueKind.Number ||
                    !point[0].TryGetDouble(out var x) || !point[1].TryGetDouble(out var y) ||
                    !double.IsFinite(x) || !double.IsFinite(y))
                {
                    return null;
                }

                coordinates.Add(new NetTopologySuite.Geometries.Coordinate(x, y));
            }

            try
            {
                linearRings.Add(factory.CreateLinearRing(coordinates.ToArray()));
            }
            catch (ArgumentException)
            {
                return null; // not a closed/valid ring
            }
        }

        // First ring is the exterior; the remainder are holes.
        var holes = linearRings.Count > 1 ? linearRings.GetRange(1, linearRings.Count - 1).ToArray() : null;
        return factory.CreatePolygon(linearRings[0], holes);
    }

    private static bool TryGetDoubleProperty(JsonElement element, string property, out double value)
    {
        value = 0;
        return element.TryGetProperty(property, out var child) &&
               child.ValueKind == JsonValueKind.Number &&
               child.TryGetDouble(out value) &&
               double.IsFinite(value);
    }

    private static RenderingRuleMapping MapColormapArguments(Dictionary<string, object?> arguments)
    {
        // GSR supports a named ColorrampName or an explicit Colormap array of
        // [value, r, g, b] (optionally with a) stops. An explicit array wins; otherwise a
        // recognised ColorrampName is resolved to anchor stops over the display range.
        if (!arguments.TryGetValue("Colormap", out var raw) || raw is not JsonElement element)
        {
            if (TryGetString(arguments, "ColorrampName", out var rampName))
            {
                if (NamedColorRamp.TryResolve(rampName, out var namedColormap))
                {
                    return RenderingRuleMapping.Executable(null, namedColormap);
                }

                return RenderingRuleMapping.NotImplemented(
                    $"Colormap ColorrampName '{rampName}' is not implemented. Supported named ramps: {NamedColorRamp.SupportedNamesText()}. " +
                    "Alternatively supply an explicit Colormap array of [value, r, g, b].");
            }

            // A "Colorramp" object (algorithmic/multipart ramp definition) is a richer structure
            // than a named ramp: it is resolved by evaluating the ramp's colour-space arc into the
            // same canonical RasterColormap the named-ramp path produces, so it flows through the
            // shared render pipeline unchanged. Unsupported/unknown ramp forms are rejected
            // explicitly (501 recognised-but-unsupported, 400 malformed) rather than ignored.
            if (TryGetColorrampElement(arguments, out var rampElement))
            {
                var resolution = InlineColorRamp.Resolve(rampElement);
                return resolution.Status switch
                {
                    InlineColorRampStatus.Resolved => RenderingRuleMapping.Executable(null, resolution.Colormap),
                    InlineColorRampStatus.Unsupported => RenderingRuleMapping.NotImplemented(
                        resolution.Error ?? "Colormap inline Colorramp form is not supported on this service."),
                    _ => RenderingRuleMapping.Invalid(
                        resolution.Error ?? "Colormap inline Colorramp object is invalid."),
                };
            }

            return RenderingRuleMapping.Invalid("Colormap raster function requires a Colormap array of [value, r, g, b] stops, a ColorrampName, or an inline Colorramp object.");
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
        {
            return RenderingRuleMapping.Invalid("Colormap must be a non-empty array of [value, r, g, b] stops.");
        }

        var entries = new List<RasterColormapEntry>(element.GetArrayLength());
        foreach (var stop in element.EnumerateArray())
        {
            if (stop.ValueKind != JsonValueKind.Array || stop.GetArrayLength() < 4)
            {
                return RenderingRuleMapping.Invalid("Each Colormap stop must be [value, r, g, b] (alpha optional).");
            }

            if (stop[0].ValueKind != JsonValueKind.Number || !stop[0].TryGetDouble(out var value) || !double.IsFinite(value))
            {
                return RenderingRuleMapping.Invalid("Colormap stop value must be a finite number.");
            }

            if (!TryParseChannel(stop[1], out var red) ||
                !TryParseChannel(stop[2], out var green) ||
                !TryParseChannel(stop[3], out var blue))
            {
                return RenderingRuleMapping.Invalid("Colormap stop RGB channels must be finite numbers.");
            }

            byte alpha = 255;
            if (stop.GetArrayLength() >= 5 && !TryParseChannel(stop[4], out alpha))
            {
                return RenderingRuleMapping.Invalid("Colormap stop alpha channel must be a finite number.");
            }

            entries.Add(new RasterColormapEntry(value, red, green, blue, alpha));
        }

        return RenderingRuleMapping.Executable(null, new RasterColormap { Entries = entries });
    }

    // GSR encodes the inline ramp under either "Colorramp" or "ColorRamp"; accept both spellings.
    private static bool TryGetColorrampElement(Dictionary<string, object?> arguments, out JsonElement element)
    {
        element = default;
        if ((arguments.TryGetValue("Colorramp", out var raw) || arguments.TryGetValue("ColorRamp", out raw)) &&
            raw is JsonElement json)
        {
            element = json;
            return true;
        }

        return false;
    }

    private static bool TryParseChannel(JsonElement element, out byte channel)
    {
        if (element.ValueKind == JsonValueKind.Number &&
            element.TryGetDouble(out var value) &&
            double.IsFinite(value))
        {
            channel = (byte)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0.0, 255.0);
            return true;
        }

        channel = 0;
        return false;
    }

    private static RenderingRuleMapping MapStretchArguments(Dictionary<string, object?> arguments)
    {
        if (!TryGetInt(arguments, "StretchType", out var stretchType))
        {
            // GSR applies a default (min-max / DRA-style) display stretch when a Stretch
            // function carries no explicit StretchType. Map a bare {"rasterFunction":"Stretch"}
            // to a MinMax stretch so it renders through the supported stretch path instead of
            // 400-ing; the store auto-derives the min/max bounds from the raster's persisted
            // statistics and cleanly skips the stretch when no statistics are available.
            stretchType = StretchTypeMinMax;
        }

        switch (stretchType)
        {
            case StretchTypeNone:
                return RenderingRuleMapping.Executable(null);

            case StretchTypeMinMax:
                return RenderingRuleMapping.Executable(WithStatistics(
                    new RasterStretch { StretchType = RasterStretchType.MinMax },
                    arguments));

            case StretchTypeStandardDeviation:
                {
                    var stretch = new RasterStretch { StretchType = RasterStretchType.StandardDeviation };
                    if (TryGetDouble(arguments, "NumberOfStandardDeviations", out var n))
                    {
                        if (!double.IsFinite(n) || n <= 0)
                        {
                            return RenderingRuleMapping.Invalid("Stretch NumberOfStandardDeviations must be a finite positive number.");
                        }

                        stretch = stretch with { NumberOfStandardDeviations = n };
                    }

                    return RenderingRuleMapping.Executable(WithStatistics(stretch, arguments));
                }

            case StretchTypePercentClip:
                {
                    var stretch = new RasterStretch { StretchType = RasterStretchType.PercentClip };
                    if (TryGetDouble(arguments, "MinPercent", out var minPercent))
                    {
                        if (!double.IsFinite(minPercent) || minPercent < 0)
                        {
                            return RenderingRuleMapping.Invalid("Stretch MinPercent must be a finite non-negative number.");
                        }

                        stretch = stretch with { MinPercent = minPercent };
                    }

                    if (TryGetDouble(arguments, "MaxPercent", out var maxPercent))
                    {
                        if (!double.IsFinite(maxPercent) || maxPercent < 0)
                        {
                            return RenderingRuleMapping.Invalid("Stretch MaxPercent must be a finite non-negative number.");
                        }

                        stretch = stretch with { MaxPercent = maxPercent };
                    }

                    return RenderingRuleMapping.Executable(WithStatistics(stretch, arguments));
                }

            default:
                return RenderingRuleMapping.NotImplemented(
                    $"Stretch StretchType {stretchType.ToString(CultureInfo.InvariantCulture)} is not implemented on this service. " +
                    "Supported types: MinMax (5), StandardDeviation (3), PercentClip (6).");
        }
    }

    // GSR supplies precomputed per-band statistics as Statistics: [[min, max, mean, stddev], ...].
    private static RasterStretch WithStatistics(RasterStretch stretch, Dictionary<string, object?> arguments)
    {
        if (!arguments.TryGetValue("Statistics", out var raw) ||
            raw is not JsonElement element ||
            element.ValueKind != JsonValueKind.Array ||
            element.GetArrayLength() == 0)
        {
            return stretch;
        }

        var mins = new List<double>();
        var maxes = new List<double>();
        foreach (var band in element.EnumerateArray())
        {
            if (band.ValueKind != JsonValueKind.Array || band.GetArrayLength() < 2)
            {
                return stretch;
            }

            if (band[0].ValueKind != JsonValueKind.Number || band[1].ValueKind != JsonValueKind.Number ||
                !band[0].TryGetDouble(out var min) || !band[1].TryGetDouble(out var max) ||
                !double.IsFinite(min) || !double.IsFinite(max))
            {
                return stretch;
            }

            mins.Add(min);
            maxes.Add(max);
        }

        return stretch with { StatisticsMin = mins.ToArray(), StatisticsMax = maxes.ToArray() };
    }

    private static bool TryGetInt(Dictionary<string, object?> arguments, string key, out int value)
    {
        value = 0;
        if (!arguments.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case JsonElement json when json.ValueKind == JsonValueKind.Number && json.TryGetInt32(out var parsed):
                value = parsed;
                return true;
            case JsonElement json when json.ValueKind == JsonValueKind.String && int.TryParse(json.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fromString):
                value = fromString;
                return true;
            case int i:
                value = i;
                return true;
            case long l:
                value = (int)l;
                return true;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fromBoxed):
                value = fromBoxed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryGetString(Dictionary<string, object?> arguments, string key, out string value)
    {
        value = string.Empty;
        if (!arguments.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case JsonElement json when json.ValueKind == JsonValueKind.String:
                value = json.GetString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(value);
            case string s:
                value = s;
                return !string.IsNullOrWhiteSpace(value);
            default:
                return false;
        }
    }

    private static bool TryGetDouble(Dictionary<string, object?> arguments, string key, out double value)
    {
        value = 0;
        if (!arguments.TryGetValue(key, out var raw) || raw is null)
        {
            return false;
        }

        switch (raw)
        {
            case JsonElement json when json.ValueKind == JsonValueKind.Number && json.TryGetDouble(out var parsed):
                value = parsed;
                return true;
            case JsonElement json when json.ValueKind == JsonValueKind.String && double.TryParse(json.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromString):
                value = fromString;
                return true;
            case double d:
                value = d;
                return true;
            case int i:
                value = i;
                return true;
            case long l:
                value = l;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var fromBoxed):
                value = fromBoxed;
                return true;
            default:
                return false;
        }
    }
}
