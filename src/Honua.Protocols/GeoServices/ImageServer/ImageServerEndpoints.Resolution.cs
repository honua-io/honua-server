// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Read-only GeoServices REST ImageServer surface; anonymous by design. POST
// variants of exportImage/identify/query/computeStatistics mirror the GET form
// and perform no server-side mutation. Each route group opts into
// AllowAnonymous explicitly so authorization-policy tooling can see the intent
// rather than treating it as an accidental gap.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Caching;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Primitives;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.ImageServer;

internal static partial class ImageServerEndpoints
{
    private static Task<IResult> ResolveLayerAndRunAsync(
        LayerCall call,
        Func<ImageServerLayerResolution, Task<IResult>> execute)
        => ResolveAndRunAsync(
            () => ResolveImageLayerAsync(call.LayerId, call.Context, call.CancellationToken, call.Operation),
            execute);

    private static Task<IResult> ResolveServiceAndRunAsync(
        ServiceCall call,
        Func<ImageServerLayerResolution, Task<IResult>> execute)
        => ResolveAndRunAsync(
            () => ResolveImageServiceLayerAsync(call.ServiceId, call.Context, call.CancellationToken, call.Operation),
            execute);

    private static async Task<IResult> ResolveAndRunAsync(
        Func<Task<ImageServerLayerResolution>> resolve,
        Func<ImageServerLayerResolution, Task<IResult>> execute)
    {
        var resolution = await resolve().ConfigureAwait(false);
        return resolution.ErrorResult ?? await execute(resolution);
    }

    private static async Task<ImageServerLayerResolution> ResolveImageServiceLayerAsync(
        string serviceId,
        HttpContext context,
        CancellationToken cancellationToken,
        AuthorizationOperation authorizationOperation = AuthorizationOperation.Query)
    {
        var resolver = context.RequestServices.GetRequiredService<IImageServerLayerResolver>();
        var resolution = await resolver.ResolveFirstAccessibleLayerAsync(
            serviceId,
            context,
            authorizationOperation,
            cancellationToken).ConfigureAwait(false);
        ImageServerV2Lookups.RecordRouteBinding(context, resolution, authorizationOperation);
        RecordImageServerLayerUsage(context, resolution);
        return resolution;
    }

    private static async Task<IResult?> ValidateImageLayerAsync(
        int layerId,
        HttpContext context,
        CancellationToken cancellationToken,
        Honua.Core.Features.Authorization.Domain.AuthorizationOperation authorizationOperation =
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Query)
        => (await ResolveImageLayerAsync(
            layerId,
            context,
            cancellationToken,
            authorizationOperation).ConfigureAwait(false))
            .ErrorResult;

    private static async Task<ImageServerLayerResolution> ResolveImageLayerAsync(
        int layerId,
        HttpContext context,
        CancellationToken cancellationToken,
        Honua.Core.Features.Authorization.Domain.AuthorizationOperation authorizationOperation =
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Query)
    {
        // A service-scoped route has already resolved and authorized its own publication for
        // this storage layer; re-validating by storage id alone could bind (and authorize) a
        // different publication that shares the layer.
        if (ImageServerV2Lookups.TryGetRouteBinding(context, layerId, authorizationOperation, out var routeResolution))
        {
            RecordImageServerLayerUsage(context, routeResolution);
            return routeResolution;
        }

        var resolver = context.RequestServices.GetRequiredService<IImageServerLayerResolver>();
        var resolution = await resolver.ValidateLayerAsync(
            layerId,
            context,
            authorizationOperation,
            cancellationToken).ConfigureAwait(false);
        ImageServerV2Lookups.RecordRouteBinding(context, resolution, authorizationOperation);
        RecordImageServerLayerUsage(context, resolution);
        return resolution;
    }

    private static void RecordImageServerLayerUsage(HttpContext context, ImageServerLayerResolution resolution)
    {
        if (resolution.ErrorResult is not null)
        {
            return;
        }

        var layerId = resolution.PublicationLayerIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ?? resolution.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var path = context.Request.Path.Value ?? string.Empty;
        var lastSlash = path.LastIndexOf('/');
        var operation = lastSlash >= 0 && lastSlash + 1 < path.Length ? path[(lastSlash + 1)..] : context.Request.Method;
        Honua.Infrastructure.Observability.LayerUsageContext.Record(
            context,
            new Honua.Infrastructure.Observability.LayerUsageObservation("geoservices", operation, [layerId])
            {
                Service = resolution.ServiceId,
                Bbox = context.Request.Query.TryGetValue("bbox", out var bbox) && !string.IsNullOrWhiteSpace(bbox.ToString())
                    ? bbox.ToString().Trim()
                    : null
            });
    }

    private static bool IsSupportedJsonResponseFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedExportResponseFormat(string? format)
        => IsSupportedJsonResponseFormat(format) ||
           string.Equals(format, InlineImageFormat, StringComparison.OrdinalIgnoreCase);

    private static async Task<(IReadOnlyDictionary<string, StringValues>? Values, IResult? Error)> ReadPostValuesAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (bodyValues is not null)
        {
            return (bodyValues, null);
        }

        if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
        {
            return (null, GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType));
        }

        return (null, StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body."));
    }

    private static Dictionary<string, StringValues> MergeQueryAndBodyValues(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> bodyValues)
    {
        var merged = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in bodyValues)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }

    private static ExportImageRequest CreateExportImageRequest(IReadOnlyDictionary<string, StringValues> values)
        => new()
        {
            Bbox = ImageServerRequestValues.GetString(values, "bbox"),
            Size = ImageServerRequestValues.GetString(values, "size"),
            ImageSr = ImageServerRequestValues.GetString(values, "imageSR") ?? ImageServerRequestValues.GetString(values, "imageSr"),
            BboxSr = ImageServerRequestValues.GetString(values, "bboxSR") ?? ImageServerRequestValues.GetString(values, "bboxSr"),
            Format = ImageServerRequestValues.GetString(values, "format") ?? "png",
            PixelType = ImageServerRequestValues.GetString(values, "pixelType"),
            NoData = ImageServerRequestValues.GetString(values, "noData"),
            NoDataInterpretation = ImageServerRequestValues.GetString(values, "noDataInterpretation") ?? "esriNoDataMatchAny",
            Interpolation = ImageServerRequestValues.GetString(values, "interpolation"),
            Compression = ImageServerRequestValues.GetString(values, "compression"),
            CompressionQuality = TryGetInt(values, "compressionQuality"),
            BandIds = ImageServerRequestValues.GetString(values, "bandIds"),
            MosaicRule = ImageServerRequestValues.GetString(values, "mosaicRule"),
            RenderingRule = ImageServerRequestValues.GetString(values, "renderingRule"),
            MultidimensionalDefinition = ImageServerRequestValues.GetString(values, "multidimensionalDefinition"),
            Time = ImageServerRequestValues.GetString(values, "time"),
            F = ImageServerRequestValues.GetString(values, "f") ?? "json"
        };

    private static ExportImageRequest CreateRasterItemImageRequest(
        IReadOnlyDictionary<string, StringValues> values,
        long rasterId)
        => LockToRaster(CreateExportImageRequest(values), rasterId);

    // Thumbnail is a small rendered preview of one raster item. It reuses the shared export
    // pipeline (no new data pathway): the item is locked via mosaicRule and a small default size
    // is applied when the client does not request one. Unlike the item image resource, thumbnail
    // defaults to returning image bytes (f=image) so the resource behaves like the GSR thumbnail
    // preview, while still honouring an explicit f=json/pjson for an href envelope.
    private const string DefaultThumbnailSize = "200,200";

    private static ExportImageRequest CreateRasterItemThumbnailRequest(
        IReadOnlyDictionary<string, StringValues> values,
        long rasterId)
    {
        var item = LockToRaster(CreateExportImageRequest(values), rasterId);
        return item with { Size = item.Size ?? DefaultThumbnailSize, F = ImageServerRequestValues.GetString(values, "f") ?? InlineImageFormat };
    }

    // A raster item renders one locked raster, so the time and multidimensional slices that choose
    // between rasters are not forwarded.
    private static ExportImageRequest LockToRaster(ExportImageRequest request, long rasterId)
        => request with
        {
            MosaicRule = FormattableString.Invariant($"{{\"mosaicMethod\":\"esriMosaicLockRaster\",\"lockRasterIds\":[{rasterId}]}}"),
            MultidimensionalDefinition = null,
            Time = null,
        };

    internal static IdentifyRequest CreateIdentifyRequest(IReadOnlyDictionary<string, StringValues> values)
        => new()
        {
            Geometry = ImageServerRequestValues.GetString(values, "geometry") ?? string.Empty,
            GeometryType = ImageServerRequestValues.GetString(values, "geometryType") ?? "esriGeometryPoint",
            Sr = ImageServerRequestValues.GetString(values, "sr"),
            MosaicRule = ImageServerRequestValues.GetString(values, "mosaicRule"),
            RenderingRule = ImageServerRequestValues.GetString(values, "renderingRule"),
            MultidimensionalDefinition = ImageServerRequestValues.GetString(values, "multidimensionalDefinition"),
            PixelSize = TryParsePixelSize(values, "pixelSize"),
            Time = ImageServerRequestValues.GetString(values, "time"),
            ReturnGeometry = TryGetBool(values, "returnGeometry") ?? true,
            ReturnCatalogItems = TryGetBool(values, "returnCatalogItems") ?? false,
            F = ImageServerRequestValues.GetString(values, "f") ?? "json"
        };

    private static int? TryGetInt(IReadOnlyDictionary<string, StringValues> values, string key)
        => int.TryParse(ImageServerRequestValues.GetString(values, key), CultureInfo.InvariantCulture, out var value) ? value : null;

    internal static int? TryParsePixelSize(IReadOnlyDictionary<string, StringValues> values, string key)
    {
        var raw = ImageServerRequestValues.GetString(values, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
        {
            return intValue;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) &&
            double.IsFinite(doubleValue))
        {
            return TryRoundPositivePixelSize(Math.Abs(doubleValue));
        }

        if (trimmed.Contains(','))
        {
            var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 &&
                double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var px) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var py) &&
                double.IsFinite(px) &&
                double.IsFinite(py))
            {
                return TryRoundPositivePixelSize((Math.Abs(px) + Math.Abs(py)) / 2.0);
            }
        }

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var hasX = TryReadJsonDouble(doc.RootElement, "x", out var px);
                    var hasY = TryReadJsonDouble(doc.RootElement, "y", out var py);
                    if (hasX && hasY)
                    {
                        return TryRoundPositivePixelSize((Math.Abs(px) + Math.Abs(py)) / 2.0);
                    }

                    if (hasX)
                    {
                        return TryRoundPositivePixelSize(Math.Abs(px));
                    }
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;

        static int? TryRoundPositivePixelSize(double magnitude)
        {
            if (magnitude <= 0d || magnitude > int.MaxValue)
            {
                return null;
            }

            var rounded = Math.Round(magnitude, MidpointRounding.AwayFromZero);
            return rounded is >= 1d and <= int.MaxValue ? (int)rounded : 1;
        }
    }
}
