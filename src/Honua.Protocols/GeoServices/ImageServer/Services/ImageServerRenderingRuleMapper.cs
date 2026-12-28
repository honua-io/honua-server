// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Protocols.GeoServices.ImageServer.Models;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal enum ImageServerRenderingRuleSpecStatus
{
    Mapped,
    DeferredToLegacy,
    Invalid,
    NotImplemented,
}

internal readonly record struct ImageServerRenderingRuleSpecResult
{
    public required ImageServerRenderingRuleSpecStatus Status { get; init; }

    public RasterRenderSpec? Spec { get; init; }

    public string? Reason { get; init; }

    public static ImageServerRenderingRuleSpecResult Mapped(RasterRenderSpec spec)
        => new() { Status = ImageServerRenderingRuleSpecStatus.Mapped, Spec = spec };

    public static ImageServerRenderingRuleSpecResult Deferred(string reason)
        => new() { Status = ImageServerRenderingRuleSpecStatus.DeferredToLegacy, Reason = reason };

    public static ImageServerRenderingRuleSpecResult Invalid(string reason)
        => new() { Status = ImageServerRenderingRuleSpecStatus.Invalid, Reason = reason };

    public static ImageServerRenderingRuleSpecResult NotImplemented(string reason)
        => new() { Status = ImageServerRenderingRuleSpecStatus.NotImplemented, Reason = reason };
}

// Lowers GSR ImageServer renderingRule chains (Stretch, Colormap, ExtractBand, BandArithmetic)
// into the canonical RasterRenderSpec while deferring spatial or statistics-dependent rules
// (Clip, terrain functions, stretches without known bounds) to the legacy pipeline.
internal static class ImageServerRenderingRuleMapper
{
    internal static ImageServerRenderingRuleSpecResult TryMapJson(
        string? renderingRuleJson,
        IReadOnlyList<RasterRescaleRange>? resolvedStretchBounds = null)
    {
        if (string.IsNullOrWhiteSpace(renderingRuleJson))
        {
            return ImageServerRenderingRuleSpecResult.Mapped(RasterRenderSpec.Default);
        }

        RasterFunctionDocument document;
        try
        {
            document = JsonSerializer.Deserialize(renderingRuleJson, ImageServerJsonContext.Default.RasterFunctionDocument)
                ?? throw new JsonException("Empty renderingRule document.");
        }
        catch (JsonException)
        {
            return ImageServerRenderingRuleSpecResult.Invalid("renderingRule must be a valid raster function document.");
        }

        return TryMap(document, resolvedStretchBounds);
    }

    internal static ImageServerRenderingRuleSpecResult TryMap(
        RasterFunctionDocument document,
        IReadOnlyList<RasterRescaleRange>? resolvedStretchBounds = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);
        if (!mapping.Supported)
        {
            var reason = mapping.Reason ?? "renderingRule is not supported on this service.";
            return mapping.IsNotImplemented
                ? ImageServerRenderingRuleSpecResult.NotImplemented(reason)
                : ImageServerRenderingRuleSpecResult.Invalid(reason);
        }

        if (mapping.ClipRegion is not null || mapping.Terrain is not null)
        {
            return ImageServerRenderingRuleSpecResult.Deferred(
                "Clip and terrain renderingRule functions require spatial neighborhood execution.");
        }

        return IsNoOp(mapping)
            ? ImageServerRenderingRuleSpecResult.Mapped(RasterRenderSpec.Default)
            : BuildMappedSpec(document, mapping, resolvedStretchBounds);
    }

    private static ImageServerRenderingRuleSpecResult BuildMappedSpec(
        RasterFunctionDocument document,
        RenderingRuleMapping mapping,
        IReadOnlyList<RasterRescaleRange>? resolvedStretchBounds)
    {
        var (rescale, deferredReason) = ResolveRescale(mapping.Stretch, resolvedStretchBounds);
        if (deferredReason is not null)
        {
            return ImageServerRenderingRuleSpecResult.Deferred(deferredReason);
        }

        var (bands, expression, bandError) = ResolveBandPipeline(mapping);
        if (bandError is not null)
        {
            return ImageServerRenderingRuleSpecResult.Invalid(bandError);
        }

        var (colormapName, inlineColormap) = ResolveColormap(document, mapping.Colormap, rescale is not null);
        var spec = new RasterRenderSpec
        {
            Bands = bands,
            Expression = expression,
            Rescale = rescale,
            ColormapName = colormapName,
            Colormap = inlineColormap,
            IsDefault = false,
        };

        return RasterRenderRules.Validate(spec) is { } validationError
            ? ImageServerRenderingRuleSpecResult.Deferred(validationError.Message)
            : ImageServerRenderingRuleSpecResult.Mapped(spec);
    }

    private static bool IsNoOp(RenderingRuleMapping mapping)
        => mapping.Stretch is null
            && mapping.Colormap is null
            && mapping.Bands is null
            && mapping.BandArithmetic is null;

    private static (IReadOnlyList<RasterRescaleRange>? Rescale, string? DeferredReason) ResolveRescale(
        RasterStretch? stretch,
        IReadOnlyList<RasterRescaleRange>? resolvedStretchBounds)
    {
        if (stretch is not { } value)
        {
            return (null, null);
        }

        if (BuildExplicitBounds(value) is { } explicitRanges)
        {
            return (explicitRanges, null);
        }

        if (resolvedStretchBounds is { Count: > 0 } && AreFiniteRanges(resolvedStretchBounds))
        {
            return (resolvedStretchBounds.ToArray(), null);
        }

        return (null, "Stretch renderingRule requires explicit Statistics or pre-resolved raster statistics bounds.");
    }

    private static RasterRescaleRange[]? BuildExplicitBounds(RasterStretch stretch)
    {
        if (stretch.StatisticsMin is not { Length: > 0 } mins
            || stretch.StatisticsMax is not { Length: > 0 } maxes
            || mins.Length != maxes.Length)
        {
            return null;
        }

        var built = new RasterRescaleRange[mins.Length];
        for (var i = 0; i < mins.Length; i++)
        {
            if (!double.IsFinite(mins[i]) || !double.IsFinite(maxes[i]))
            {
                return null;
            }

            built[i] = new RasterRescaleRange(mins[i], maxes[i]);
        }

        return built;
    }

    private static bool AreFiniteRanges(IReadOnlyList<RasterRescaleRange> ranges)
    {
        for (var i = 0; i < ranges.Count; i++)
        {
            if (!double.IsFinite(ranges[i].Min) || !double.IsFinite(ranges[i].Max))
            {
                return false;
            }
        }

        return true;
    }

    private static (IReadOnlyList<int>? Bands, RasterExpression? Expression, string? Error) ResolveBandPipeline(
        RenderingRuleMapping mapping)
    {
        if (mapping.BandArithmetic is not { } arithmetic)
        {
            return (mapping.Bands, null, null);
        }

        if (mapping.Bands is not { Length: > 0 } selectedBands)
        {
            return (null, arithmetic.ToRasterExpression(), null);
        }

        if (arithmetic.InfraredBand > selectedBands.Length || arithmetic.VisibleBand > selectedBands.Length)
        {
            return (null, null, "BandArithmetic band index exceeds the bands produced by ExtractBand.");
        }

        var remapped = arithmetic with
        {
            InfraredBand = selectedBands[arithmetic.InfraredBand - 1],
            VisibleBand = selectedBands[arithmetic.VisibleBand - 1],
        };
        return (null, remapped.ToRasterExpression(), null);
    }

    private static (string? ColormapName, RasterColormap? InlineColormap) ResolveColormap(
        RasterFunctionDocument document,
        RasterColormap? mappedColormap,
        bool hasStretch)
    {
        if (mappedColormap is null)
        {
            return (null, null);
        }

        var (rampName, isContinuousRamp) = InspectColormapOrigin(document);
        if (rampName is not null && MatchesCatalogTable(rampName, mappedColormap))
        {
            return (rampName.Trim().ToLowerInvariant(), null);
        }

        // GSR ST_ColorMap interpolates across the 0..255 display range for stretched outputs and
        // named/algorithmic ramps; sampling to 256 whole-level entries preserves exact parity.
        return hasStretch || isContinuousRamp
            ? (null, SampleDisplayColormap(mappedColormap))
            : (null, mappedColormap);
    }

    private static bool MatchesCatalogTable(string rampName, RasterColormap mappedColormap)
    {
        if (RasterColormapCatalog.Find(rampName) is not { } catalogTable)
        {
            return false;
        }

        return catalogTable.Span.SequenceEqual(RasterColormapInterpolator.Sample(mappedColormap));
    }

    private static RasterColormap SampleDisplayColormap(RasterColormap source)
    {
        var sampled = RasterColormapInterpolator.Sample(source);
        var entries = new RasterColormapEntry[RasterColormapCatalog.EntryCount];
        for (var value = 0; value < RasterColormapCatalog.EntryCount; value++)
        {
            var offset = value * 4;
            entries[value] = new RasterColormapEntry(
                value,
                sampled[offset],
                sampled[offset + 1],
                sampled[offset + 2],
                sampled[offset + 3]);
        }

        return new RasterColormap { Entries = entries };
    }

    private static (string? RampName, bool IsContinuousRamp) InspectColormapOrigin(RasterFunctionDocument document)
    {
        var current = document;
        for (var depth = 0; depth < ImageServerRasterFunctionPlanner.MaxChainDepth; depth++)
        {
            var args = current.RasterFunctionArguments;
            if (args is null)
            {
                return (null, false);
            }

            if (string.Equals(current.RasterFunction, "Colormap", StringComparison.OrdinalIgnoreCase))
            {
                return InspectColormapArguments(args);
            }

            if (ReadNestedDocument(args) is not { } nested)
            {
                return (null, false);
            }

            current = nested;
        }

        return (null, false);
    }

    private static (string? RampName, bool IsContinuousRamp) InspectColormapArguments(Dictionary<string, object?> args)
    {
        if (args.ContainsKey("Colormap"))
        {
            return (null, false);
        }

        if (args.TryGetValue("ColorrampName", out var rawName))
        {
            var name = rawName switch
            {
                JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
                string s => s,
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(name))
            {
                return (name, true);
            }
        }

        return (null, args.ContainsKey("Colorramp") || args.ContainsKey("ColorRamp"));
    }

    private static RasterFunctionDocument? ReadNestedDocument(Dictionary<string, object?> args)
        => args.TryGetValue("Raster", out var raw) && raw is JsonElement { ValueKind: JsonValueKind.Object } el
            ? JsonSerializer.Deserialize(el.GetRawText(), ImageServerJsonContext.Default.RasterFunctionDocument)
            : null;
}
