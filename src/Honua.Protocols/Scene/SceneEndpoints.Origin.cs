// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Protocols.Scene;

internal static partial class SceneEndpoints
{
    private const int RevisionChangedRetrySeconds = 1;

    private sealed record OriginAsset
    {
        public required HttpContext Context { get; init; }

        public required SceneDataset Scene { get; init; }

        public required SceneObjectAssetMetadata Metadata { get; init; }

        public required ISceneObjectOriginReader Reader { get; init; }

        public required SceneResponseCaching Caching { get; init; }

        public required SceneDeliverySurface Surface { get; init; }

        public required string ETag { get; init; }
    }

    private readonly record struct SceneResponseCaching(TimeSpan MaxAge, SceneAccessTokenTransport TokenTransport);

    // One scene asset a request asks the object origin for, and how its response may be cached.
    private sealed record OriginAssetRequest
    {
        public required HttpContext Context { get; init; }

        public required SceneDataset Scene { get; init; }

        public required string AssetPath { get; init; }

        public required SceneDeliverySurface Surface { get; init; }

        public required SceneResponseCaching Caching { get; init; }
    }

    internal static async Task EnsureLocalAssetsAsync(
        HttpContext context,
        SceneDataset scene,
        CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<ISceneAssetHydrator>() is { } hydrator)
        {
            await hydrator.EnsureLocalAsync(scene, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<IResult> ServeLocalAssetAsync(
        OriginAssetRequest request,
        ResolvedSceneAsset resolved,
        ILogger logger)
    {
        var (context, scene, surface) = (request.Context, request.Scene, request.Surface);
        var isProtected = scene.AccessPolicy is not null;

        SceneDeliveryMetrics.RecordOriginRequest(
            new SceneOriginEvent(SceneOriginKind.Local, SceneOriginOperation.Metadata, SceneOriginOutcome.Ok));
        var etag = await ConfigurationResponseETag.ForResponseAsync(context, ComputeETag(resolved.File), resolved.ContentType)
            .ConfigureAwait(false);
        SetCacheHeaders(context, etag, resolved.File, request.Caching.MaxAge, isProtected, scene.CachePolicy, request.Caching.TokenTransport);

        if (TryAnswerLocalWithoutBody(request, resolved, etag) is { } answered)
        {
            return answered;
        }

        var fileLength = resolved.File.Length;
        var cacheOutcome = context.Request.Headers.ContainsKey(HeaderNames.Range)
            ? SceneCacheOutcome.Bypass
            : ResolveUnrangedCacheOutcome(surface, scene, request.Caching.TokenTransport);
        SceneDeliveryMetrics.RecordCacheResponse(SceneDeliveryMetrics.ToCacheSurface(surface), cacheOutcome);
        TrackLocalFileDelivery(request, isProtected ? SceneAccessTier.Protected : SceneAccessTier.Public, fileLength);

        Log.ServingAsset(logger, scene.Id, request.AssetPath, resolved.ContentType, fileLength);
        return Results.File(
            resolved.File.FullName,
            resolved.ContentType,
            lastModified: resolved.File.LastWriteTimeUtc,
            entityTag: EntityTagHeaderValue.Parse(etag),
            enableRangeProcessing: true);
    }

    private static IResult? TryAnswerLocalWithoutBody(
        OriginAssetRequest request,
        ResolvedSceneAsset resolved,
        string etag)
    {
        var context = request.Context;
        var cacheSurface = SceneDeliveryMetrics.ToCacheSurface(request.Surface);
        var ifNoneMatch = context.Request.Headers[HeaderNames.IfNoneMatch].ToString();
        if (!context.RequestServices.GetRequiredService<IETagService>().IsModified(ifNoneMatch, etag))
        {
            SceneDeliveryMetrics.RecordCacheResponse(cacheSurface, SceneCacheOutcome.NotModified);
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (!HttpMethods.IsHead(context.Request.Method))
        {
            return null;
        }

        SceneDeliveryMetrics.RecordCacheResponse(cacheSurface, SceneCacheOutcome.Bypass);
        context.Response.ContentType = resolved.ContentType;
        context.Response.ContentLength = resolved.File.Length;
        return Results.Empty;
    }

    private static void TrackLocalFileDelivery(
        OriginAssetRequest request,
        SceneAccessTier accessTier,
        long fileLength)
    {
        var response = request.Context.Response;
        response.OnStarting(() =>
        {
            if (response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status206PartialContent)
            {
                var bytes = response.ContentLength ?? fileLength;
                var operation = response.StatusCode == StatusCodes.Status206PartialContent
                    ? SceneOriginOperation.RangeRead
                    : SceneOriginOperation.Read;
                var originEvent = new SceneOriginEvent(SceneOriginKind.Local, operation, SceneOriginOutcome.Ok);
                SceneDeliveryMetrics.RecordOriginRequest(originEvent);
                SceneDeliveryMetrics.RecordOriginBytes(originEvent, bytes);
                SceneDeliveryMetrics.RecordEgressBytes(request.Surface, accessTier, bytes);
            }

            return Task.CompletedTask;
        });
    }

    private static SceneCacheOutcome ResolveUnrangedCacheOutcome(
        SceneDeliverySurface surface,
        SceneDataset scene,
        SceneAccessTokenTransport tokenTransport)
        => surface == SceneDeliverySurface.Copc
            || scene.AccessPolicy is not null
            || scene.CachePolicy?.NoStore == true
            || tokenTransport != SceneAccessTokenTransport.None
            ? SceneCacheOutcome.Bypass
            : SceneCacheOutcome.Miss;

    private static async Task<IResult> ServeFromObjectOriginAsync(OriginAssetRequest request, CancellationToken cancellationToken)
    {
        var context = request.Context;
        var asset = await FindOriginAssetAsync(request, cancellationToken).ConfigureAwait(false);
        if (asset is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene asset was not found.");
        }

        if (AnswerWithoutBody(asset) is { } answered)
        {
            return answered;
        }

        var maxRangeBytes = context.RequestServices
            .GetRequiredService<IOptions<SceneObjectOriginOptions>>().Value.RangeReadCeilingBytes;
        var requested = ReadRequestedRange(asset);
        if (requested.Outcome is ByteRangeOutcome.Unsatisfiable)
        {
            return RangeNotSatisfiable(asset);
        }

        // Every range client must accept a full response, so a range above the read ceiling is ignored, not refused.
        var usesRange = requested.Outcome is ByteRangeOutcome.Satisfiable && requested.Length <= maxRangeBytes;
        SceneByteRange? range = usesRange ? new SceneByteRange(requested.Start, requested.Length) : null;
        return await StreamOriginAssetAsync(asset, range, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OriginAsset?> FindOriginAssetAsync(OriginAssetRequest request, CancellationToken cancellationToken)
    {
        var (context, scene) = (request.Context, request.Scene);
        var reader = context.RequestServices.GetRequiredService<ISceneObjectOriginReader>();
        var metadata = await reader.GetMetadataAsync(scene, request.AssetPath, cancellationToken).ConfigureAwait(false);
        return metadata is null
            ? null
            : new OriginAsset
            {
                Context = context,
                Scene = scene,
                Metadata = metadata,
                Reader = reader,
                Caching = request.Caching,
                Surface = request.Surface,
                ETag = await ConfigurationResponseETag
                    .ForResponseAsync(context, metadata.ETag, metadata.ContentType)
                    .ConfigureAwait(false)
            };
    }

    // A failed precondition, an unchanged representation, or a HEAD request.
    private static IResult? AnswerWithoutBody(OriginAsset asset)
    {
        var request = asset.Context.Request;
        var lastModified = DateTimeOffset.FromUnixTimeSeconds(asset.Metadata.LastModifiedUtc.ToUnixTimeSeconds());
        if (RepresentationConditions.Evaluate(request.Headers, EntityTagHeaderValue.Parse(asset.ETag), lastModified) is { } statusCode)
        {
            SetRepresentationHeaders(asset);
            if (statusCode == StatusCodes.Status304NotModified)
            {
                SceneDeliveryMetrics.RecordCacheResponse(
                    SceneDeliveryMetrics.ToCacheSurface(asset.Surface), SceneCacheOutcome.NotModified);
            }

            return Results.StatusCode(statusCode);
        }

        if (!HttpMethods.IsHead(request.Method))
        {
            return null;
        }

        SceneDeliveryMetrics.RecordCacheResponse(
            SceneDeliveryMetrics.ToCacheSurface(asset.Surface), SceneCacheOutcome.Bypass);
        SetRepresentationHeaders(asset);
        asset.Context.Response.ContentType = asset.Metadata.ContentType;
        asset.Context.Response.ContentLength = asset.Metadata.ContentLength;
        return Results.Empty;
    }

    private static RequestedByteRange ReadRequestedRange(OriginAsset asset)
        => RangeHeaderApplies(asset)
            ? RequestedByteRange.Parse(asset.Context.Request.Headers[HeaderNames.Range].ToString(), asset.Metadata.ContentLength)
            : RequestedByteRange.NotApplicable;

    private static bool RangeHeaderApplies(OriginAsset asset)
    {
        var headers = asset.Context.Request.Headers;
        return !string.IsNullOrWhiteSpace(headers[HeaderNames.Range])
            && RepresentationConditions.RangeApplies(headers, EntityTagHeaderValue.Parse(asset.ETag));
    }

    private static IResult RangeNotSatisfiable(OriginAsset asset)
    {
        SetRepresentationHeaders(asset);
        asset.Context.Response.Headers[HeaderNames.ContentRange] =
            string.Create(CultureInfo.InvariantCulture, $"bytes */{asset.Metadata.ContentLength}");
        return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
    }

    // Validators and cache headers go out only with the revision they describe, so they wait for a successful open.
    private static async Task<IResult> StreamOriginAssetAsync(
        OriginAsset asset,
        SceneByteRange? range,
        CancellationToken cancellationToken)
    {
        await using var read = await asset.Reader
            .OpenReadAsync(asset.Scene, asset.Metadata, range, cancellationToken)
            .ConfigureAwait(false);
        if (read is not { Status: SceneObjectAssetReadStatus.Found, Content: { } content })
        {
            return OriginReadFailure(asset, read);
        }

        SetRepresentationHeaders(asset);
        var response = asset.Context.Response;
        response.ContentType = asset.Metadata.ContentType;
        response.ContentLength = range?.Length ?? asset.Metadata.ContentLength;
        if (range is { } slice)
        {
            response.StatusCode = StatusCodes.Status206PartialContent;
            response.Headers[HeaderNames.ContentRange] =
                string.Create(CultureInfo.InvariantCulture, $"bytes {slice.Start}-{slice.End}/{asset.Metadata.ContentLength}");
        }

        var cacheOutcome = range.HasValue
            ? SceneCacheOutcome.Bypass
            : ResolveUnrangedCacheOutcome(asset.Surface, asset.Scene, asset.Caching.TokenTransport);
        SceneDeliveryMetrics.RecordCacheResponse(SceneDeliveryMetrics.ToCacheSurface(asset.Surface), cacheOutcome);

        await content.CopyToAsync(response.Body, cancellationToken).ConfigureAwait(false);
        SceneDeliveryMetrics.RecordEgressBytes(
            asset.Surface,
            asset.Scene.AccessPolicy is not null ? SceneAccessTier.Protected : SceneAccessTier.Public,
            content.Position);
        return Results.Empty;
    }

    private static IResult OriginReadFailure(OriginAsset asset, SceneObjectAssetReadResult read)
    {
        var context = asset.Context;
        switch (read.Status)
        {
            case SceneObjectAssetReadStatus.RevisionChanged:
                context.Response.Headers[HeaderNames.CacheControl] = "no-store";
                return StandardErrorHelpers.CreateServiceUnavailable(
                    context,
                    "Scene asset was replaced while it was being read. Retry the request.",
                    RevisionChangedRetrySeconds);

            case SceneObjectAssetReadStatus.RangeUnsatisfiable:
                return RangeNotSatisfiable(asset);

            case SceneObjectAssetReadStatus.ByteBudgetExceeded:
                return StandardErrorHelpers.CreatePayloadTooLarge(
                    context,
                    read.ErrorDetail ?? "Requested scene asset exceeds the direct-stream byte ceiling.");

            case SceneObjectAssetReadStatus.InvalidPath:
            case SceneObjectAssetReadStatus.OutsideRoot:
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid scene asset path.");

            default:
                return StandardErrorHelpers.CreateNotFound(context, "Scene asset was not found.");
        }
    }

    private static void SetRepresentationHeaders(OriginAsset asset)
        => SetMetadataCacheHeaders(
            asset.Context,
            asset.ETag,
            asset.Metadata.LastModifiedUtc,
            asset.Caching.MaxAge,
            asset.Scene.AccessPolicy is not null,
            asset.Scene.CachePolicy,
            asset.Caching.TokenTransport);
}
