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
    private static Task<IResult> ExportTilesJobCancel(
        int id,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.CancelJobAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobCancelByService(
        string serviceId,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.CancelJobAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobResult(
        int id,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobResultAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobResultByService(
        string serviceId,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobResultAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static async Task<IResult> KeyPropertiesGet(
        int id,
        string? f,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetKeyPropertiesAsync(context, id, cancellationToken);
    }

    private static Task<IResult> KeyPropertiesGetByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => KeyPropertiesGet(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> KeyPropertiesPost(
        int id,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetKeyPropertiesAsync(context, id, cancellationToken);
    }

    private static Task<IResult> KeyPropertiesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerKeyPropertiesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => KeyPropertiesPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetLegend(
        int id,
        string? f,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f) && !string.Equals(f, "png", StringComparison.OrdinalIgnoreCase))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetLegendAsync(context, id, cancellationToken, asPng: string.Equals(f, "png", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<IResult> GetLegendByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetLegend(resolution.LayerId, f, context, handler, cancellationToken));

    // POST mirror of /legend. The GSR API for Python ImageryLayer.legend() and the JS API
    // POST to /legend; without this route the SDK receives a 405. Merge form/body over
    // the query like the other dual-method ImageServer operations so f and renderingRule can
    // arrive via either transport, then defer to the same legend handler as GET.
    private static async Task<IResult> GetLegendPost(
        int id,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        var format = ImageServerRequestValues.GetString(merged, "f");
        if (!IsSupportedJsonResponseFormat(format) && !string.Equals(format, "png", StringComparison.OrdinalIgnoreCase))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetLegendAsync(context, id, cancellationToken, ImageServerRequestValues.GetString(merged, "renderingRule"),
            asPng: string.Equals(format, "png", StringComparison.OrdinalIgnoreCase));
    }

    private static Task<IResult> GetLegendPostByService(
        string serviceId,
        HttpContext context,
        ImageServerLegendHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetLegendPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetColormap(
        int id,
        string? f,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var renderingRule = context.Request.Query["renderingRule"].ToString();
        return await handler.GetColormapAsync(context, id, renderingRule, cancellationToken);
    }

    private static Task<IResult> GetColormapByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetColormap(resolution.LayerId, f, context, handler, cancellationToken));

    // POST mirror of /colormap. Merges form/body over the query like the other dual-method
    // ImageServer operations so f and renderingRule can arrive via either transport.
    private static async Task<IResult> GetColormapPost(
        int id,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetColormapAsync(context, id, ImageServerRequestValues.GetString(merged, "renderingRule"), cancellationToken);
    }

    private static Task<IResult> GetColormapPostByService(
        string serviceId,
        HttpContext context,
        ImageServerRasterMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetColormapPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeClassStatisticsGet(
        int id,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeClassStatisticsRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputeClassStatisticsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeClassStatisticsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeClassStatisticsPost(
        int id,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (bodyValues is null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context, readError ?? "Invalid request body.");
        }

        var merged = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in bodyValues)
        {
            merged[pair.Key] = pair.Value;
        }

        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(merged, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        if (!TryValidateComputeClassStatisticsRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputeClassStatisticsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeClassStatisticsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeClassStatisticsPost(resolution.LayerId, context, handler, cancellationToken));
}
