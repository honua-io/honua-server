// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerLegendHandler
{
    internal const int MaxColormapLegendEntries = 256;
    private const int DefaultClassCount = 5;

    private static readonly (string Channel, SKColor Color)[] DisplayChannels =
    [
        ("Red", new SKColor(255, 0, 0)),
        ("Green", new SKColor(0, 255, 0)),
        ("Blue", new SKColor(0, 0, 255)),
    ];

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly ImageServerLegendSwatchBuilder _swatchBuilder;
    private readonly ILogger<ImageServerLegendHandler> _logger;

    public ImageServerLegendHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ImageServerLegendSwatchBuilder swatchBuilder,
        ILogger<ImageServerLegendHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _swatchBuilder = swatchBuilder ?? throw new ArgumentNullException(nameof(swatchBuilder));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> GetLegendAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken,
        string? renderingRule = null,
        bool asPng = false)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "legend",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-legend");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            var rasters = await _rasterStore.ListRastersAsync(layerId, cancellationToken);
            var renderingRuleValue = renderingRule ?? context.Request.Query["renderingRule"].ToString();
            var cogs = rasters.Length == 0 ? await ReadCogStatisticsAsync(context, new(new(snapshot, resolved.Publication, []), renderingRuleValue), cancellationToken) : null;
            if (cogs?.Refusal is { } refusal)
            {
                return refusal;
            }

            if (rasters.Length == 0 && cogs is null)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "No rasters found for layer.");
            }

            // When a renderingRule supplies a Colormap, the legend reflects that colormap so
            // it matches the rendered image; otherwise it shows what the default image draws.
            // The renderingRule arrives via the query string on GET and via the merged
            // form/query values on POST; callers pass the resolved value in.
            LegendEntry[] swatches;
            string legendType;
            if (TryGetColormap(renderingRuleValue, out var colormap))
            {
                if (colormap.Entries.Count > MaxColormapLegendEntries)
                {
                    return StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"Colormap legends support at most {MaxColormapLegendEntries} entries.");
                }

                legendType = "Colormap";
                swatches = BuildColormapSwatches(colormap);
            }
            else
            {
                var picture = cogs is not null
                    ? DescribeCogPicture(cogs)
                    : DescribeRasterPicture(await _rasterStore.GetDefaultDisplayStatisticsAsync(
                        layerId, rasters.Select(static raster => raster.Id).ToArray(), cancellationToken));
                (legendType, swatches) = picture.IsColor
                    ? ("RGB Composite", BuildCompositeSwatches())
                    : ("Stretched", BuildGreySwatches(picture));
            }

            var response = new LegendResponse
            {
                Layers =
                [
                    new LegendLayer
                    {
                        LayerId = 0,
                        LayerName = resolved.DisplayName,
                        LayerType = "Raster Layer",
                        MinScale = 0,
                        MaxScale = 0,
                        LegendType = legendType,
                        Legend = swatches,
                    },
                ],
            };

            ImageServerLog.LegendGenerated(_logger, layerId, swatches.Length);
            scope.SetSuccess(swatches.Length);

            if (asPng)
            {
                var image = LegendImageComposer.ComposeSwatches(
                    swatches.Select(entry => (entry.Label, Convert.FromBase64String(entry.ImageData))).ToArray(),
                    ImageServerLegendSwatchBuilder.SwatchWidth, ImageServerLegendSwatchBuilder.SwatchHeight);
                return Results.Bytes(image, "image/png");
            }

            return Results.Json(response, ImageServerJsonContext.Default.LegendResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.LegendFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while generating the legend.");
        }
    }

    // A layer whose imagery is only registered COGs stretches over its COGs' band 1 statistics; a
    // colormap legend needs none, only that the COGs exist.
    private static async Task<ImageServerCogStatisticsResult?> ReadCogStatisticsAsync(
        HttpContext context, CogLegendQuery query, CancellationToken cancellationToken)
    {
        if (!TryGetColormap(query.RenderingRule, out _))
        {
            return await ImageServerCogStatistics.TryComputeAsync(context, new ImageServerCogStatisticsRequest(query.Layer, [1], 1), cancellationToken).ConfigureAwait(false);
        }

        var registrations = await ImageServerCogRasters.ListCogOnlyAsync(context, query.Layer, cancellationToken).ConfigureAwait(false);
        var refusal = ImageServerCogRasters.IsEntitled(context) ? null : ImageServerCogRasters.PaymentRequired(context);
        return registrations.Length == 0 ? null : new ImageServerCogStatisticsResult([], [], refusal);
    }

    private sealed record CogLegendQuery(ImageServerCogLayer Layer, string? RenderingRule);

    // Parses a renderingRule and extracts an explicit Colormap, if present. Best-effort:
    // an absent/invalid/non-colormap rule simply returns false so the default legend is used.
    private static bool TryGetColormap(string? renderingRule, out RasterColormap colormap)
    {
        colormap = null!;
        if (string.IsNullOrWhiteSpace(renderingRule))
        {
            return false;
        }

        try
        {
            var document = System.Text.Json.JsonSerializer.Deserialize(
                renderingRule, ImageServerJsonContext.Default.RasterFunctionDocument);
            if (document is null)
            {
                return false;
            }

            var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);
            if (mapping is { Supported: true, Colormap: { } resolved })
            {
                colormap = resolved;
                return true;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Ignore: fall back to the default legend.
        }

        return false;
    }

    private LegendEntry[] BuildColormapSwatches(RasterColormap colormap)
    {
        var sorted = colormap.Entries.OrderBy(static e => e.Value).ToArray();
        var entries = new LegendEntry[sorted.Length];
        for (var i = 0; i < sorted.Length; i++)
        {
            var entry = sorted[i];
            entries[i] = BuildEntry(
                FormattableString.Invariant($"{entry.Value:0.##}"),
                new SKColor(entry.Red, entry.Green, entry.Blue, entry.Alpha),
                [entry.Value, entry.Value]);
        }

        return entries;
    }

    private static DefaultPicture DescribeRasterPicture(RasterStatistics[] displayedBands)
    {
        var stretch = DefaultDisplayStretch.Resolve(displayedBands)?[0] ?? StretchBounds.Byte;
        return new DefaultPicture(displayedBands.FirstOrDefault(), stretch.ToDisplayByte)
        {
            IsColor = displayedBands.Length >= DefaultDisplayStretch.ColorBands,
        };
    }

    // Each tile of a 16-bit COG is stretched over its own samples, so over several tiles the greys
    // of the whole layer's range are the closest single legend.
    private static DefaultPicture DescribeCogPicture(ImageServerCogStatisticsResult cogs)
    {
        var band = cogs.Statistics.FirstOrDefault();
        if (cogs.TopCog is not { } layout)
        {
            return new DefaultPicture(band, StretchBounds.Byte.ToDisplayByte);
        }

        var range = (band.MinValue ?? 0, band.MaxValue ?? 0);
        return new DefaultPicture(band, sample => CogTileEncoder.ToDisplayGrey(layout, sample, range))
        {
            IsColor = layout.BandCount == DefaultDisplayStretch.ColorBands,
        };
    }

    private LegendEntry[] BuildCompositeSwatches()
        => DisplayChannels
            .Select((channel, index) => BuildEntry(FormattableString.Invariant($"{channel.Channel}: Band_{index + 1}"), channel.Color, values: null))
            .ToArray();

    private LegendEntry[] BuildGreySwatches(DefaultPicture picture)
    {
        var min = picture.Band.MinValue ?? 0;
        var max = picture.Band.MaxValue ?? 255;
        if (max <= min)
        {
            return [BuildEntry(FormattableString.Invariant($"{min:0.##}"), picture.ColorOf(min), [min, min])];
        }

        var step = (max - min) / DefaultClassCount;
        var entries = new LegendEntry[DefaultClassCount];
        for (var i = 0; i < DefaultClassCount; i++)
        {
            var classMin = min + step * i;
            var classMax = i == DefaultClassCount - 1 ? max : min + step * (i + 1);

            // Sampling end to end, one sample per class, shows both the darkest and the lightest grey.
            var sample = min + ((max - min) * i / (DefaultClassCount - 1));
            entries[i] = BuildEntry(
                FormattableString.Invariant($"{classMin:0.##} – {classMax:0.##}"), picture.ColorOf(sample), [classMin, classMax]);
        }

        return entries;
    }

    private LegendEntry BuildEntry(string label, SKColor color, double[]? values)
    {
        var swatch = _swatchBuilder.Render(color);
        return new LegendEntry
        {
            Label = label,
            ImageData = swatch.Base64Png,
            Width = swatch.Width,
            Height = swatch.Height,
            Values = values,
        };
    }

    // How the default image shows a layer: three bands as colour, or band 1 as greys.
    private sealed record DefaultPicture(RasterStatistics Band, Func<double, byte> ToGrey)
    {
        public bool IsColor { get; init; }

        public SKColor ColorOf(double sample)
        {
            var grey = ToGrey(sample);
            return new SKColor(grey, grey, grey);
        }
    }
}
