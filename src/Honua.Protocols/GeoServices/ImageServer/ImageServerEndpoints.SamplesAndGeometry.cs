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
    private static async Task<IResult> GetSamplesGet(
        int id,
        HttpContext context,
        ImageServerSamplesHandler handler,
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

        if (!TryValidateGetSamplesRequest(values, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.GetSamplesAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> GetSamplesGetByService(
        string serviceId,
        HttpContext context,
        ImageServerSamplesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSamplesGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetSamplesPost(
        int id,
        HttpContext context,
        ImageServerSamplesHandler handler,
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

        if (!TryValidateGetSamplesRequest(merged, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid request.");
        }

        return await handler.GetSamplesAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> GetSamplesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerSamplesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSamplesPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeCacheInfoGet(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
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

        return await handler.ComputeCacheInfoAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputeCacheInfoGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeCacheInfoGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeCacheInfoPost(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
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

        return await handler.ComputeCacheInfoAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputeCacheInfoPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeCacheInfoPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputePixelLocationGet(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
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

        return await handler.ComputePixelLocationAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputePixelLocationGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputePixelLocationGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputePixelLocationPost(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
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

        return await handler.ComputePixelLocationAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputePixelLocationPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputePixelLocationPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> QueryBoundaryGet(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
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

        return await handler.QueryBoundaryAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> QueryBoundaryGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryBoundaryGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> QueryBoundaryPost(
        int id,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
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

        return await handler.QueryBoundaryAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> QueryBoundaryPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCoordinateMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryBoundaryPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ProjectGet(
        int id,
        HttpContext context,
        ImageServerProjectHandler handler,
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

        return await handler.ProjectAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ProjectGetByService(
        string serviceId,
        HttpContext context,
        ImageServerProjectHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ProjectGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ProjectPost(
        int id,
        HttpContext context,
        ImageServerProjectHandler handler,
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

        return await handler.ProjectAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ProjectPostByService(
        string serviceId,
        HttpContext context,
        ImageServerProjectHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ProjectPost(resolution.LayerId, context, handler, cancellationToken));
}
