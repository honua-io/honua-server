// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Infrastructure.SharedCaching;
using Honua.Scene.Assets;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Protocols.Scene;

internal static partial class SceneEndpoints
{
    private static void MapCopcEndpoint(IEndpointRouteBuilder endpoints)
    {
        // Anonymous by design: public COPC scenes bypass auth, while protected scenes are
        // gated inline by AuthorizeSceneReadAsync (Bearer/API-key or signed access envelope).
        endpoints.MapMethods(
                "/scenes/{sceneId}/copc",
                ["GET", "HEAD"],
                HandleGetCopc)
            .WithName("GetSceneCopc")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithDisplayName("Get Scene COPC Point Cloud")
            .WithSummary("Stream byte ranges of a Cloud Optimized Point Cloud (.copc.laz) scene")
            .WithDescription("Serves bounded HTTP 206 Partial Content byte ranges and HEAD metadata for a COPC scene.")
            .WithTags(ScenesTag)
            .AllowAnonymous()
            .CacheOutput(static policy => policy.NoCache())
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: SceneContentTypes.CopcContentType)
            .Produces(StatusCodes.Status206PartialContent, contentType: SceneContentTypes.CopcContentType)
            .Produces(StatusCodes.Status304NotModified)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status402PaymentRequired)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status412PreconditionFailed)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status416RangeNotSatisfiable)
            .Produces(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleGetCopc(
        string sceneId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        [FromServices] IOptions<OutputCacheTtlOptions> cacheOptions,
        [FromServices] IOptions<SceneObjectOriginOptions> originOptions,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Scene.SceneEndpoints");
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required.");
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null || SceneServingProjection.ResolveServingFormat(scene) != SceneServingFormat.Copc)
        {
            return StandardErrorHelpers.CreateNotFound(context, "COPC scene was not found.");
        }

        var (denied, tokenTransport) = AuthorizeSceneRead(context, scene, logger);
        if (denied is not null)
        {
            return denied;
        }

        var request = new OriginAssetRequest
        {
            Context = context,
            Scene = scene,
            AssetPath = scene.TilesetFileName,
            Surface = SceneDeliverySurface.Copc,
            Caching = new SceneResponseCaching(cacheOptions.Value.SceneTileAsset, tokenTransport),
        };
        var asset = await FindOriginAssetAsync(request, cancellationToken).ConfigureAwait(false);
        if (asset is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "COPC scene asset was not found.");
        }

        // The stored file may carry any extension; this route always serves it as COPC.
        asset = asset with { Metadata = asset.Metadata with { ContentType = SceneContentTypes.CopcContentType } };
        return AnswerWithoutBody(asset)
            ?? await WriteCopcBodyAsync(asset, originOptions.Value, cancellationToken).ConfigureAwait(false);
    }

    // A point cloud is too large to fall back to a full response, so a range that cannot be honoured is refused.
    private static async Task<IResult> WriteCopcBodyAsync(
        OriginAsset asset,
        SceneObjectOriginOptions originOptions,
        CancellationToken cancellationToken)
    {
        if (RangeHeaderApplies(asset))
        {
            var requested = RequestedByteRange.Parse(
                asset.Context.Request.Headers[HeaderNames.Range].ToString(), asset.Metadata.ContentLength);
            return requested.Outcome is ByteRangeOutcome.Satisfiable && requested.Length <= originOptions.RangeReadCeilingBytes
                ? await StreamOriginAssetAsync(asset, new SceneByteRange(requested.Start, requested.Length), cancellationToken)
                    .ConfigureAwait(false)
                : RangeNotSatisfiable(asset);
        }

        var maxFullBytes = Math.Max(1, originOptions.MaxCopcFullResponseBytes);
        if (asset.Metadata.ContentLength > maxFullBytes)
        {
            SetRepresentationHeaders(asset);
            return StandardErrorHelpers.CreatePayloadTooLarge(
                asset.Context,
                string.Create(CultureInfo.InvariantCulture,
                    $"COPC asset is {asset.Metadata.ContentLength} bytes, exceeding the {maxFullBytes}-byte full-response limit. Use HTTP Range requests (Accept-Ranges: bytes)."));
        }

        return await StreamOriginAssetAsync(asset, range: null, cancellationToken).ConfigureAwait(false);
    }
}
