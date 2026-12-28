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
    private static async Task<IResult> QueryCatalogGet(
        int id,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return await handler.QueryCatalogAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> QueryCatalogGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryCatalogGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> QueryCatalogPost(
        int id,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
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

        return await handler.QueryCatalogAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> QueryCatalogPostByService(
        string serviceId,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => QueryCatalogPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetRasterCatalogItem(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        if (!IsSupportedJsonResponseFormat(f))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.GetCatalogItemAsync(context, id, rasterId, cancellationToken);
    }

    private static Task<IResult> GetRasterCatalogItemByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerCatalogQueryHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterCatalogItem(
            resolution.LayerId,
            rasterId,
            f,
            context,
            handler,
            cancellationToken));

    private static async Task<IResult> GetRasterItemImage(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteRasterItemImageAsync(
            id, rasterId, context, handler, publicationId: null, cancellationToken);

    private static async Task<IResult> ExecuteRasterItemImageAsync(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        if (publicationId is null)
        {
            var resolution = await ResolveImageLayerAsync(
                id,
                context,
                cancellationToken,
                Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export);
            if (resolution.ErrorResult is not null)
            {
                return resolution.ErrorResult;
            }

            id = resolution.LayerId;
            publicationId = resolution.PublicationId;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return await handler.ExportImageAsync(
            context,
            id,
            CreateRasterItemImageRequest(values, rasterId),
            publicationId!,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export,
            cancellationToken);
    }

    private static Task<IResult> GetRasterItemImageByService(
        string serviceId,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteRasterItemImageAsync(
            resolution.LayerId,
            rasterId,
            context,
            handler,
            resolution.PublicationId,
            cancellationToken));

    private static Task<IResult> GetRasterItemInfo(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetInfoAsync, cancellationToken);

    private static Task<IResult> GetRasterItemKeyProperties(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetKeyPropertiesAsync, cancellationToken);

    private static Task<IResult> GetRasterItemHistograms(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetHistogramsAsync, cancellationToken);

    private static async Task<IResult> ExecuteRasterItemMetadataAsync(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        Func<HttpContext, int, long, CancellationToken, Task<IResult>> execute,
        CancellationToken cancellationToken)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return IsSupportedJsonResponseFormat(f)
            ? await execute(context, id, rasterId, cancellationToken)
            : CreateUnsupportedJsonFormatResult(context);
    }

    private static Task<IResult> GetRasterItemInfoByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetInfoAsync, cancellationToken);

    private static Task<IResult> GetRasterItemKeyPropertiesByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetKeyPropertiesAsync, cancellationToken);

    private static Task<IResult> GetRasterItemHistogramsByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetHistogramsAsync, cancellationToken);

    private static Task<IResult> ExecuteRasterItemMetadataByServiceAsync(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        Func<HttpContext, int, long, CancellationToken, Task<IResult>> execute,
        CancellationToken cancellationToken)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteRasterItemMetadataAsync(
                resolution.LayerId, rasterId, f, context, execute, cancellationToken));

    private static Task<IResult> GetRasterItemImageSupportData(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetImageSupportDataAsync, cancellationToken);

    private static Task<IResult> GetRasterItemImageSupportDataByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetImageSupportDataAsync, cancellationToken);

    private static Task<IResult> GetRasterItemRasterFile(
        int id,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataAsync(id, rasterId, f, context, handler.GetRasterFileAsync, cancellationToken);

    private static Task<IResult> GetRasterItemRasterFileByService(
        string serviceId,
        long rasterId,
        string? f,
        HttpContext context,
        ImageServerRasterItemHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteRasterItemMetadataByServiceAsync(
            serviceId, rasterId, f, context, handler.GetRasterFileAsync, cancellationToken);

    private static async Task<IResult> GetRasterItemThumbnail(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteRasterItemThumbnailAsync(
            id, rasterId, context, handler, publicationId: null, cancellationToken);

    private static async Task<IResult> ExecuteRasterItemThumbnailAsync(
        int id,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        string? publicationId,
        CancellationToken cancellationToken)
    {
        if (publicationId is null)
        {
            var resolution = await ResolveImageLayerAsync(
                id,
                context,
                cancellationToken,
                Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export);
            if (resolution.ErrorResult is not null)
            {
                return resolution.ErrorResult;
            }

            id = resolution.LayerId;
            publicationId = resolution.PublicationId;
        }

        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        return await handler.ExportImageAsync(
            context,
            id,
            CreateRasterItemThumbnailRequest(values, rasterId),
            publicationId!,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export,
            cancellationToken);
    }

    private static Task<IResult> GetRasterItemThumbnailByService(
        string serviceId,
        long rasterId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteRasterItemThumbnailAsync(
            resolution.LayerId,
            rasterId,
            context,
            handler,
            resolution.PublicationId,
            cancellationToken));
}
