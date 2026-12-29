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
    private static async Task<IResult> GetServiceInfo(
        int id,
        string? f,
        HttpContext context,
        ImageServerMetadataHandler handler,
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

        return await handler.GetServiceInfoAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetServiceInfoByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetServiceInfo(resolution.LayerId, f, context, handler, cancellationToken));

    // On a real GSR ImageServer, `…/ImageServer/conf.json` returns the SAME
    // service-descriptor document as `…/ImageServer?f=json` (verified against a
    // public GSR ImageServer: conf.json yields the extent/
    // spatialReference/… service info, not a tile-cache schema). The GSR
    // Maps SDK for .NET native runtime reads this while loading an
    // ImageServiceRaster; a 404 here makes LoadAsync fail with
    // "could not read configuration data". Serve the service descriptor (always
    // JSON, the runtime does not send f=json) so the dynamic load proceeds.
    private static async Task<IResult> GetTileCacheConf(
        int id,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
    {
        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.GetServiceInfoAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetTileCacheConfByService(
        string serviceId,
        HttpContext context,
        ImageServerMetadataHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetTileCacheConf(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetMultidimensionalInfo(
        int id,
        string? f,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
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

        return await handler.GetMultidimensionalInfoAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetMultidimensionalInfoByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetMultidimensionalInfo(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetMultidimensionalInfoPost(
        int id,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        return await GetMultidimensionalInfo(id, ImageServerRequestValues.GetString(merged, "f"), context, handler, cancellationToken);
    }

    private static Task<IResult> GetMultidimensionalInfoPostByService(
        string serviceId,
        HttpContext context,
        ImageServerMultidimensionalInfoHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetMultidimensionalInfoPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> GetSlices(
        int id,
        string? f,
        HttpContext context,
        ImageServerSlicesHandler handler,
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

        return await handler.GetSlicesAsync(context, id, cancellationToken);
    }

    private static Task<IResult> GetSlicesByService(
        string serviceId,
        string? f,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSlices(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetSlicesPost(
        int id,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        return await GetSlices(id, ImageServerRequestValues.GetString(merged, "f"), context, handler, cancellationToken);
    }

    private static Task<IResult> GetSlicesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerSlicesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetSlicesPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ExportImage(
        int id,
        [AsParameters] ExportImageRequest request,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteExportImageAsync(id, request, context, handler, cancellationToken);

    private static Task<IResult> ExportImageByService(
        string serviceId,
        [AsParameters] ExportImageRequest request,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportImageAsync(
            resolution.LayerId,
            request,
            context,
            handler,
            cancellationToken,
            resolution.PublicationId));

    private sealed class ExportImagePostCall
    {
        public required int LayerId { get; init; }
        public required HttpContext Context { get; init; }
        public required ImageServerExportHandler Handler { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public string? PublicationId { get; init; }
    }

    private static Task<IResult> ExportImagePost(
        int id,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ExecuteExportImagePostAsync(new()
        {
            LayerId = id,
            Context = context,
            Handler = handler,
            CancellationToken = cancellationToken
        });

    private static Task<IResult> ExportImagePostByService(
        string serviceId,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportImagePostAsync(new()
            {
                LayerId = resolution.LayerId,
                Context = context,
                Handler = handler,
                CancellationToken = cancellationToken,
                PublicationId = resolution.PublicationId
            }));

    private static async Task<IResult> ExecuteExportImagePostAsync(ExportImagePostCall call)
    {
        var bodyValues = await ReadPostValuesAsync(call.Context, call.CancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var request = CreateExportImageRequest(MergeQueryAndBodyValues(call.Context, bodyValues.Values!));
        return await ExecuteExportImageAsync(
            call.LayerId,
            request,
            call.Context,
            call.Handler,
            call.CancellationToken,
            call.PublicationId);
    }

    private static async Task<IResult> ExecuteExportImageAsync(
        int id,
        ExportImageRequest request,
        HttpContext context,
        ImageServerExportHandler handler,
        CancellationToken cancellationToken,
        string? publicationId = null)
    {
        if (!IsSupportedExportResponseFormat(request.F))
        {
            return CreateUnsupportedExportFormatResult(context);
        }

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

        return await handler.ExportImageAsync(
            context,
            id,
            request,
            publicationId!,
            Honua.Core.Features.Authorization.Domain.AuthorizationOperation.Export,
            cancellationToken);
    }

    private static async Task<IResult> Identify(
        int id,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
        => await ExecuteIdentifyAsync(
            id,
            CreateIdentifyRequest(GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query)),
            context,
            handler,
            cancellationToken);

    private static Task<IResult> IdentifyByService(
        string serviceId,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => Identify(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> IdentifyPost(
        int id,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return bodyValues.Error;
        }

        var request = CreateIdentifyRequest(MergeQueryAndBodyValues(context, bodyValues.Values!));
        return await ExecuteIdentifyAsync(id, request, context, handler, cancellationToken);
    }

    private static Task<IResult> IdentifyPostByService(
        string serviceId,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => IdentifyPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ExecuteIdentifyAsync(
        int id,
        IdentifyRequest request,
        HttpContext context,
        ImageServerIdentifyHandler handler,
        CancellationToken cancellationToken)
    {
        if (!IsSupportedJsonResponseFormat(request.F))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        var layerError = await ValidateImageLayerAsync(id, context, cancellationToken);
        if (layerError is not null)
        {
            return layerError;
        }

        return await handler.IdentifyAsync(context, id, request, cancellationToken);
    }
}
