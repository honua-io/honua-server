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
    private sealed class ImageTileCall
    {
        public required ImageServerLayerResolution Resolution { get; init; }
        public required int Level { get; init; }
        public required int Row { get; init; }
        public required int Col { get; init; }
        public required HttpContext Context { get; init; }
        public required ImageServerTileHandler Handler { get; init; }
        public required string Format { get; init; }
        public required CancellationToken CancellationToken { get; init; }
    }

    private static Task<IResult> GetImageTile(
        int id,
        int level,
        int row,
        int col,
        HttpContext context,
        ImageServerTileHandler handler,
        string format = "png",
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteImageTileAsync(new()
            {
                Resolution = resolution,
                Level = level,
                Row = row,
                Col = col,
                Context = context,
                Handler = handler,
                Format = format,
                CancellationToken = cancellationToken
            }));

    private static Task<IResult> ExecuteImageTileAsync(ImageTileCall call)
        => ImageServerTileHandler.RefuseLevelOutsideTileInfo(call.Context, call.Level) is { } error
            ? Task.FromResult(error)
            : call.Handler.GetImageTileAsync(
                call.Context,
                call.Resolution.LayerId,
                call.Level,
                call.Row,
                call.Col,
                call.Format,
                call.Resolution.PublicationId,
                call.Resolution.PublicationLayerIndex,
                call.CancellationToken);

    private static Task<IResult> GetImageTileByService(
        string serviceId,
        int level,
        int row,
        int col,
        HttpContext context,
        ImageServerTileHandler handler,
        string format = "png",
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ExecuteImageTileAsync(new()
            {
                Resolution = resolution,
                Level = level,
                Row = row,
                Col = col,
                Context = context,
                Handler = handler,
                Format = format,
                CancellationToken = cancellationToken
            }));

    private static async Task<IResult> GetWmts(
        int id,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveImageLayerAsync(id, context, cancellationToken);
        if (resolution.ErrorResult is not null)
        {
            return resolution.ErrorResult;
        }

        return await handler.HandleAsync(
            context,
            resolution.LayerId,
            id.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken,
            publicationId: resolution.PublicationId,
            cacheLayerId: resolution.PublicationLayerIndex);
    }

    private static async Task<IResult> GetWmtsRestful(
        int id,
        string restPath,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveImageLayerAsync(id, context, cancellationToken);
        if (resolution.ErrorResult is not null)
        {
            return resolution.ErrorResult;
        }

        return await handler.HandleAsync(
            context,
            resolution.LayerId,
            id.ToString(CultureInfo.InvariantCulture),
            restPath,
            resolution.PublicationId,
            resolution.PublicationLayerIndex,
            cancellationToken);
    }

    private static Task<IResult> GetWmtsByService(
        string serviceId,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => handler.HandleAsync(
                context,
                resolution.LayerId,
                serviceId,
                cancellationToken: cancellationToken,
                publicationId: resolution.PublicationId,
                cacheLayerId: resolution.PublicationLayerIndex));

    private static Task<IResult> GetWmtsRestfulByService(
        string serviceId,
        string restPath,
        HttpContext context,
        ImageServerWmtsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => handler.HandleAsync(
                context,
                resolution.LayerId,
                serviceId,
                restPath,
                resolution.PublicationId,
                resolution.PublicationLayerIndex,
                cancellationToken));

    // Read-only raster metadata child resources. Each GET validates the f format and the
    // layer, then delegates to the shared handler; each POST mirror reads the body solely to
    // honour the f parameter (GSR SDK clients hydrate these resources via POST {"f":"json"}).
    private static Task<IResult> GetStatisticsResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetStatisticsAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetStatisticsResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetStatisticsResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetStatisticsResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetStatisticsResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetStatisticsResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetStatisticsResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> GetHistogramsResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetHistogramsAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetHistogramsResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetHistogramsResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetHistogramsResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetHistogramsResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetHistogramsResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetHistogramsResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> GetRasterAttributeTableResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetRasterAttributeTableAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetRasterAttributeTableResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterAttributeTableResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetRasterAttributeTableResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetRasterAttributeTableResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetRasterAttributeTableResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterAttributeTableResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> GetRasterFunctionInfosResource(
        int id, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ExecuteRasterMetadataAsync(id, f, context, (l, ct) => handler.GetRasterFunctionInfosAsync(context, l, ct), cancellationToken);

    private static Task<IResult> GetRasterFunctionInfosResourceByService(
        string serviceId, string? f, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterFunctionInfosResource(resolution.LayerId, f, context, handler, cancellationToken));

    private static async Task<IResult> GetRasterFunctionInfosResourcePost(
        int id, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
    {
        var (f, error) = await ReadPostFormatAsync(context, cancellationToken);
        return error ?? await GetRasterFunctionInfosResource(id, f, context, handler, cancellationToken);
    }

    private static Task<IResult> GetRasterFunctionInfosResourcePostByService(
        string serviceId, HttpContext context, ImageServerRasterMetadataHandler handler, CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => GetRasterFunctionInfosResourcePost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ExecuteRasterMetadataAsync(
        int id,
        string? f,
        HttpContext context,
        Func<int, CancellationToken, Task<IResult>> handler,
        CancellationToken cancellationToken)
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

        return await handler(id, cancellationToken);
    }

    private static async Task<(string? Format, IResult? Error)> ReadPostFormatAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var bodyValues = await ReadPostValuesAsync(context, cancellationToken);
        if (bodyValues.Error != null)
        {
            return (null, bodyValues.Error);
        }

        var merged = MergeQueryAndBodyValues(context, bodyValues.Values!);
        return (ImageServerRequestValues.GetString(merged, "f"), null);
    }
}
