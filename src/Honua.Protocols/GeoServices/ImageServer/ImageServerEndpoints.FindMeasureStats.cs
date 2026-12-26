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
    private static async Task<IResult> GetKml(
        int id,
        HttpContext context,
        ImageServerKmlHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetKmlAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetKmlByService(
        string serviceId,
        HttpContext context,
        ImageServerKmlHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetKml(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> FindGet(
        int id,
        HttpContext context,
        ImageServerFindHandler handler,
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

        return await handler.FindAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> FindGetByService(
        string serviceId,
        HttpContext context,
        ImageServerFindHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => FindGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> FindPost(
        int id,
        HttpContext context,
        ImageServerFindHandler handler,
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

        return await handler.FindAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> FindPostByService(
        string serviceId,
        HttpContext context,
        ImageServerFindHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => FindPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> MeasureGet(
        int id,
        HttpContext context,
        ImageServerMeasureHandler handler,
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

        return await handler.MeasureAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> MeasureGetByService(
        string serviceId,
        HttpContext context,
        ImageServerMeasureHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => MeasureGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> MeasurePost(
        int id,
        HttpContext context,
        ImageServerMeasureHandler handler,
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

        return await handler.MeasureAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> MeasurePostByService(
        string serviceId,
        HttpContext context,
        ImageServerMeasureHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => MeasurePost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeStatisticsHistogramsGet(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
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

        if (!TryValidateComputeStatisticsHistogramsRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, new StatisticsRequest { LayerId = id, Values = values, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeStatisticsHistogramsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeStatisticsHistogramsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeStatisticsHistogramsPost(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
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

        if (!TryValidateComputeStatisticsHistogramsRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeAsync(context, new StatisticsRequest { LayerId = id, Values = merged, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeStatisticsHistogramsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeStatisticsHistogramsPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeHistogramsGet(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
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

        if (!TryValidateComputeStatisticsHistogramsRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeHistogramsAsync(context, new StatisticsRequest { LayerId = id, Values = values, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeHistogramsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeHistogramsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeHistogramsPost(
        int id,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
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

        if (!TryValidateComputeStatisticsHistogramsRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.ComputeHistogramsAsync(context, new StatisticsRequest { LayerId = id, Values = merged, Aoi = StatisticsAoi.Required }, cancellationToken);
    }

    private static Task<IResult> ComputeHistogramsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerStatisticsHistogramsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeHistogramsPost(resolution.LayerId, context, handler, cancellationToken));
}
