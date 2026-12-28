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
    private static async Task<IResult> ComputeTiePointsGet(
        int id,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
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

        return await handler.ComputeTiePointsAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> ComputeTiePointsGetByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeTiePointsGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> ComputeTiePointsPost(
        int id,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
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

        return await handler.ComputeTiePointsAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> ComputeTiePointsPostByService(
        string serviceId,
        HttpContext context,
        ImageServerComputeTiePointsHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => ComputeTiePointsPost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> CalculateVolumeGet(
        int id,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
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

        return await handler.CalculateVolumeAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> CalculateVolumeGetByService(
        string serviceId,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => CalculateVolumeGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> CalculateVolumePost(
        int id,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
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

        return await handler.CalculateVolumeAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> CalculateVolumePostByService(
        string serviceId,
        HttpContext context,
        ImageServerCalculateVolumeHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => CalculateVolumePost(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> EstimateExportTilesSizeGet(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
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

        return await handler.EstimateAsync(context, id, values, cancellationToken);
    }

    private static Task<IResult> EstimateExportTilesSizeGetByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => EstimateExportTilesSizeGet(resolution.LayerId, context, handler, cancellationToken));

    private static async Task<IResult> EstimateExportTilesSizePost(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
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

        return await handler.EstimateAsync(context, id, merged, cancellationToken);
    }

    private static Task<IResult> EstimateExportTilesSizePostByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken },
            resolution => EstimateExportTilesSizePost(resolution.LayerId, context, handler, cancellationToken));

    private static Task<IResult> ExportTilesGet(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesGetAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static async Task<IResult> ExecuteExportTilesGetAsync(
        int storageLayerId,
        string publicationId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken)
    {
        var values = GeoServicesRequestValueHelpers.ToCaseInsensitiveDictionary(context.Request.Query);
        if (!IsSupportedJsonResponseFormat(ImageServerRequestValues.GetString(values, "f")))
        {
            return CreateUnsupportedJsonFormatResult(context);
        }

        return await handler.ExportTilesAsync(
            context,
            storageLayerId,
            values,
            publicationId,
            cancellationToken);
    }

    private static Task<IResult> ExportTilesGetByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesGetAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static Task<IResult> ExportTilesPost(
        int id,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesPostAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static async Task<IResult> ExecuteExportTilesPostAsync(
        int storageLayerId,
        string publicationId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken)
    {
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

        return await handler.ExportTilesAsync(
            context,
            storageLayerId,
            merged,
            publicationId,
            cancellationToken);
    }

    private static Task<IResult> ExportTilesPostByService(
        string serviceId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => ExecuteExportTilesPostAsync(
            resolution.LayerId,
            resolution.PublicationId!,
            context,
            handler,
            cancellationToken));

    private static Task<IResult> ExportTilesJobStatus(
        int id,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveLayerAndRunAsync(
            new() { LayerId = id, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobStatusAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));

    private static Task<IResult> ExportTilesJobStatusByService(
        string serviceId,
        string jobId,
        HttpContext context,
        ImageServerExportTilesHandler handler,
        CancellationToken cancellationToken = default)
        => ResolveServiceAndRunAsync(
            new() { ServiceId = serviceId, Context = context, CancellationToken = cancellationToken, Operation = AuthorizationOperation.Export },
            resolution => handler.GetJobStatusAsync(
            context,
            resolution.LayerId,
            jobId,
            resolution.PublicationId!,
            cancellationToken));
}
