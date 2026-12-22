// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.SharedCaching;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Scene.Models;
using Honua.Scene.Assets;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Protocols.Scene;

internal static partial class SceneEndpoints
{
    private const string ScenesTag = "Scenes";

    // Comma-separated `Vary` value for credential-authorized protected scene
    // responses. `Authorization` covers Bearer and Basic-compat (used by
    // ApiKeyAuthenticationHandler) auth; `X-API-Key` covers the canonical
    // API-key transport. Both are required so a private cache cannot reuse a
    // response across requests with different credentials when only one of the
    // two headers carried the credential that authorized the body.
    private const string CredentialVaryHeaders = "Authorization, X-API-Key";

    public static IEndpointRouteBuilder MapSceneEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // Anonymous by design: public scenes intentionally bypass auth, while
        // protected scenes are gated inline by AccessPolicyHelpers.RequireAccess
        // inside HandleIssueAccessEnvelope. Marking the route AllowAnonymous
        // documents that decision for authorization-policy tooling.
        endpoints.MapPost(
                "/scenes/{sceneId}/access-envelope",
                HandleIssueAccessEnvelope)
            .WithName("IssueSceneAccessEnvelope")
            .WithDisplayName("Issue Scene Access Envelope")
            .WithSummary("Issue a short-lived signed envelope for a protected scene")
            .WithDescription(
                "Returns a short-lived HMAC-signed token that authorizes CesiumJS-style "
                + "nested tile/glTF/texture requests under the scene's asset prefix. The "
                + "caller must already hold a valid bearer credential for the scene.")
            .WithTags(ScenesTag)
            .AllowAnonymous()
            .Produces<SceneAccessEnvelope>(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapMethods(
                "/scenes/{sceneId}/tileset.json",
                ["GET", "HEAD"],
                HandleGetTilesetRoot)
            .WithName("GetSceneTileset")
            .WithDisplayName("Get Scene Root Tileset")
            .WithSummary("Get the root 3D Tiles tileset.json document for a hosted scene")
            .WithDescription("Returns the OGC 3D Tiles root document. Cesium and other 3D Tiles clients resolve nested tile content URIs relative to this URL.")
            .WithTags(ScenesTag)
            .CacheOutput("SceneTilesetMetadata")
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: SceneContentTypes.JsonContentType)
            .Produces(StatusCodes.Status206PartialContent, contentType: SceneContentTypes.JsonContentType)
            .Produces(StatusCodes.Status304NotModified)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        endpoints.MapGet(
                "/scenes/{sceneId}/exports/openusd/stage.usda",
                HandleGetOpenUsdStageManifest)
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .WithName("GetSceneOpenUsdStageManifest")
            .WithDisplayName("Get Scene OpenUSD Stage Manifest")
            .WithSummary("Export a preview USDA stage manifest for a hosted scene")
            .WithDescription(
                "Returns a deterministic USDA text-format stage manifest that preserves "
                + "Honua scene metadata and source references without converting 3D Tiles "
                + "geometry into native USD geometry.")
            .WithTags(ScenesTag)
            // Explicit no-cache decision, unlike its tileset/asset siblings:
            // this route never opted into a named output-cache policy, so it also never
            // picked up the range/no-store/access-token bypasses those policies carry.
            // Declare the decision rather than inherit one from the shared base policy.
            .CacheOutput(static policy => policy.NoCache())
            .Produces(StatusCodes.Status200OK, contentType: SceneContentTypes.OpenUsdStageContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        MapCopcEndpoint(endpoints);

        endpoints.MapMethods(
                "/scenes/{sceneId}/{*assetPath}",
                ["GET", "HEAD"],
                HandleGetSceneAsset)
            .WithName("GetSceneAsset")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithDisplayName("Get Scene Asset")
            .WithSummary("Get a 3D Tiles tile, glTF, texture, or nested tileset asset")
            .WithDescription("Serves binary tile (b3dm/i3dm/pnts/cmpt), glTF/GLB, texture, JSON, or related payloads under a hosted scene's asset prefix.")
            .WithTags(ScenesTag)
            .CacheOutput("SceneTileAsset")
            .WithSharedCacheClass(ResponseCacheClass.StaticObject)
            .Produces(StatusCodes.Status200OK, contentType: SceneContentTypes.DefaultContentType)
            .Produces(StatusCodes.Status200OK, contentType: SceneContentTypes.JsonContentType)
            .Produces(StatusCodes.Status200OK, contentType: "model/gltf-binary")
            .Produces(StatusCodes.Status200OK, contentType: "model/gltf+json")
            .Produces(StatusCodes.Status200OK, contentType: "image/png")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .Produces(StatusCodes.Status200OK, contentType: "image/webp")
            .Produces(StatusCodes.Status200OK, contentType: "image/ktx")
            .Produces(StatusCodes.Status200OK, contentType: "image/ktx2")
            .Produces(StatusCodes.Status200OK, contentType: "image/basis")
            .Produces(StatusCodes.Status206PartialContent, contentType: SceneContentTypes.DefaultContentType)
            .Produces(StatusCodes.Status304NotModified)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);

        return endpoints;
    }

    private static async Task<IResult> HandleIssueAccessEnvelope(
        string sceneId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Scene.SceneEndpoints");

        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required.");
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene was not found.");
        }

        if (scene.AccessPolicy is not { } accessPolicy)
        {
            // Public scenes do not need an envelope; returning one would
            // grant an opaque token whose signature carries no incremental
            // authorization. Make the contract explicit.
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Access envelopes are not issued for public scenes.");
        }

        var deniedResult = AccessPolicyHelpers.RequireAccess(
            context,
            layerPolicy: accessPolicy,
            servicePolicy: null,
            scope: AccessScope.Read);
        if (deniedResult is not null)
        {
            return deniedResult;
        }

        SceneAccessEnvelope envelope;
        try
        {
            // Resolve the envelope service lazily inside the try block.
            // SceneAccessEnvelopeService throws InvalidOperationException
            // from its constructor when any binding option is invalid
            // (SigningKey unset, TokenTtlMinutes or RefreshAfterFractionOfTtl
            // out of range); routing the resolve through [FromServices]
            // would surface that exception during parameter binding before
            // the catch could intercept it.
            var envelopeService = context.RequestServices
                .GetRequiredService<SceneAccessEnvelopeService>();
            envelope = envelopeService.Issue(scene.Id, accessPolicy, BaseUrlResolver.GetBaseUrl(context));
        }
        catch (InvalidOperationException ex)
        {
            // Envelope options invalid (or hash unexpectedly failed). Log the
            // misconfiguration reason so the operator can see which option is
            // broken; return a structured 500 rather than leaking the internal
            // message. The exception message is constructed from well-known
            // option keys and bounded constants only — never from caller or
            // sensitive values — so it is safe to log verbatim.
            SceneAccessLog.OptionsMisconfigured(logger, scene.Id, ex.Message);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "Scene access envelope issuance is not configured.");
        }

        SceneAccessLog.EnvelopeIssued(logger, scene.Id, envelope.ExpiresAt);

        // Tokens are short-lived credentials; never store, never share.
        context.Response.Headers[HeaderNames.CacheControl] = "no-store";
        return Results.Json(envelope, SceneAccessEnvelopeJsonContext.Default.SceneAccessEnvelope);
    }

    private static Task<IResult> HandleGetTilesetRoot(
        string sceneId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        [FromServices] IOptions<OutputCacheTtlOptions> cacheOptions,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
        => HandleAssetRequestAsync(
            sceneId,
            assetPath: null,
            context,
            registry,
            cacheOptions.Value.SceneTilesetMetadata,
            loggerFactory.CreateLogger("Honua.Protocols.Scene.SceneEndpoints"),
            cancellationToken);

    private static async Task<IResult> HandleGetOpenUsdStageManifest(
        string sceneId,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        [FromServices] IOptions<OutputCacheTtlOptions> cacheOptions,
        [FromServices] ILicenseStatusProvider licenseStatusProvider,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Honua.Protocols.Scene.SceneEndpoints");

        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required.");
        }

        var edition = licenseStatusProvider.GetCurrentStatus().Edition;
        if (edition < HonuaEdition.Pro)
        {
            return StandardErrorHelpers.CreateForbidden(
                context,
                $"OpenUSD scene manifests require the Pro edition or higher. Current edition: {edition}.");
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene was not found.");
        }

        var isProtected = scene.AccessPolicy is not null;
        if (scene.AccessPolicy is { } accessPolicy)
        {
            var deniedResult = AccessPolicyHelpers.RequireAccess(
                context,
                layerPolicy: accessPolicy,
                servicePolicy: null,
                scope: AccessScope.Read);
            if (deniedResult is not null)
            {
                return deniedResult;
            }
        }

        using var activity = HonuaTelemetry.StartActivity(SceneTelemetry.OperationOpenUsdManifest);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, SceneTelemetry.ProtocolOpenUsd);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, SceneTelemetry.OperationOpenUsdManifest);
        activity?.SetTag(SceneTelemetry.SceneIdTag, scene.Id);
        activity?.SetTag(SceneTelemetry.ProtectedTag, isProtected);

        try
        {
            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var manifestUrl = BuildSceneUrl(baseUrl, scene.Id, "/exports/openusd/stage.usda");
            var tilesetUrl = BuildSceneUrl(baseUrl, scene.Id, "/tileset.json");
            var accessEnvelopeUrl = isProtected
                ? BuildSceneUrl(baseUrl, scene.Id, "/access-envelope")
                : null;
            var recordView = await ResolveSceneDatasetRecordViewAsync(context, scene.Id, cancellationToken)
                .ConfigureAwait(false);
            var input = await OpenUsdSceneManifestReader.ReadAsync(
                scene,
                recordView,
                manifestUrl,
                tilesetUrl,
                accessEnvelopeUrl,
                cancellationToken).ConfigureAwait(false);
            var manifest = OpenUsdSceneManifestWriter.Write(input);

            activity?.SetTag(SceneTelemetry.ResultSizeTag, manifest.SizeBytes);

            var etag = await ConfigurationResponseETag.ForResponseAsync(context, manifest.ETag, SceneContentTypes.OpenUsdStageContentType).ConfigureAwait(false);
            SetDynamicSceneCacheHeaders(
                context,
                etag,
                cacheOptions.Value.SceneTilesetMetadata,
                isProtected,
                scene.CachePolicy);

            var ifNoneMatch = context.Request.Headers[HeaderNames.IfNoneMatch].ToString();
            if (!context.RequestServices.GetRequiredService<IETagService>().IsModified(ifNoneMatch, etag))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            Log.OpenUsdManifestGenerated(logger, scene.Id, manifest.SizeBytes, isProtected);
            return Results.Text(manifest.Content, SceneContentTypes.OpenUsdStageContentType, Encoding.UTF8);
        }
        catch (OpenUsdManifestValidationException ex)
        {
            activity?.SetTag(HonuaTelemetry.Tags.Error, true);
            activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, ex.Reason);
            activity?.SetTag(SceneTelemetry.ValidationFailureTag, ex.Reason);
            Log.OpenUsdManifestValidationFailed(logger, scene.Id, ex.Reason);
            return StandardErrorHelpers.CreateBadRequest(context, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetTag(HonuaTelemetry.Tags.Error, true);
            activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, ex.GetType().Name);
            Log.OpenUsdManifestFailed(logger, scene.Id, ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "OpenUSD scene manifest export failed.");
        }
    }

    private static Task<IResult> HandleGetSceneAsset(
        string sceneId,
        string assetPath,
        HttpContext context,
        [FromServices] ISceneDatasetRegistry registry,
        [FromServices] IOptions<OutputCacheTtlOptions> cacheOptions,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
        => HandleAssetRequestAsync(
            sceneId,
            assetPath,
            context,
            registry,
            cacheOptions.Value.SceneTileAsset,
            loggerFactory.CreateLogger("Honua.Protocols.Scene.SceneEndpoints"),
            cancellationToken);

    private static async Task<IResult> HandleAssetRequestAsync(
        string sceneId,
        string? assetPath,
        HttpContext context,
        ISceneDatasetRegistry registry,
        TimeSpan cacheMaxAge,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sceneId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Scene identifier is required.");
        }

        var scene = await registry.FindAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (scene is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene was not found.");
        }

        var isProtected = scene.AccessPolicy is not null;
        var (denied, tokenTransport) = AuthorizeSceneRead(context, scene, logger);
        if (denied is not null)
        {
            return denied;
        }

        if (SceneServingProjection.ResolveServingFormat(scene) == SceneServingFormat.Copc)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Use the scene's /copc endpoint for native COPC assets.");
        }

        var resolvedAssetPath = assetPath ?? scene.TilesetFileName;

        using var activity = HonuaTelemetry.StartActivity(HonuaTelemetry.Activities.TileGeneration);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, SceneTelemetry.Protocol);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, assetPath is null
            ? SceneTelemetry.OperationTileset
            : SceneTelemetry.OperationAsset);
        activity?.SetTag(SceneTelemetry.SceneIdTag, scene.Id);
        activity?.SetTag(SceneTelemetry.AssetPathTag, resolvedAssetPath);

        if (!SceneAssetResolver.TryResolve(scene, resolvedAssetPath, out var resolved, out var error))
        {
            if (error == SceneAssetResolutionError.NotFound && !string.IsNullOrWhiteSpace(scene.AssetStoragePrefix))
            {
                var originReader = context.RequestServices.GetService<ISceneObjectOriginReader>();
                if (originReader is not null)
                {
                    return await ServeFromObjectOriginAsync(
                        context,
                        scene,
                        resolvedAssetPath,
                        originReader,
                        cacheMaxAge,
                        isProtected,
                        tokenTransport,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            return MapResolutionError(context, scene, resolvedAssetPath, error, activity, logger);
        }

        var etag = await ConfigurationResponseETag.ForResponseAsync(context, ComputeETag(resolved.File), resolved.ContentType)
            .ConfigureAwait(false);
        SetCacheHeaders(context, etag, resolved.File, cacheMaxAge, isProtected, scene.CachePolicy, tokenTransport);

        var ifNoneMatch = context.Request.Headers[HeaderNames.IfNoneMatch].ToString();
        if (!context.RequestServices.GetRequiredService<IETagService>().IsModified(ifNoneMatch, etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.ContentType = resolved.ContentType;
            context.Response.ContentLength = resolved.File.Length;
            return Results.Empty;
        }

        Log.ServingAsset(logger, scene.Id, resolvedAssetPath, resolved.ContentType, resolved.File.Length);

        return Results.File(
            resolved.File.FullName,
            resolved.ContentType,
            lastModified: resolved.File.LastWriteTimeUtc,
            entityTag: EntityTagHeaderValue.Parse(etag),
            enableRangeProcessing: true);
    }

    private static (IResult? Denied, SceneAccessTokenTransport TokenTransport) AuthorizeSceneRead(
        HttpContext context,
        SceneDataset scene,
        ILogger logger)
    {
        if (scene.AccessPolicy is not { } accessPolicy)
        {
            return (null, SceneAccessTokenTransport.None);
        }

        var policyDecision = AccessPolicyHelpers.EvaluateAccess(
            context,
            layerPolicy: accessPolicy,
            servicePolicy: null,
            scope: AccessScope.Read);
        if (policyDecision.IsAllowed)
        {
            return (null, SceneAccessTokenTransport.None);
        }

        var rawToken = BypassOutputCacheOnSceneAccessTokenPolicy.TryExtractToken(context, out var extractedTransport);
        if (!string.IsNullOrEmpty(rawToken))
        {
            return ValidateEnvelopeToken(context, scene.Id, accessPolicy, rawToken, extractedTransport, logger);
        }

        SceneAccessLog.TokenMissing(logger, scene.Id);
        var missingResult = AccessPolicyHelpers.CreateAccessDeniedResult(context, policyDecision)
            ?? StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage);
        return (missingResult, SceneAccessTokenTransport.None);
    }

    private static (IResult? Denied, SceneAccessTokenTransport TokenTransport) ValidateEnvelopeToken(
        HttpContext context,
        string sceneId,
        AccessPolicy accessPolicy,
        string rawToken,
        SceneAccessTokenTransport extractedTransport,
        ILogger logger)
    {
        EnvelopeValidationResult validation;
        try
        {
            var envelopeService = context.RequestServices.GetRequiredService<SceneAccessEnvelopeService>();
            validation = envelopeService.Validate(rawToken, sceneId, accessPolicy);
        }
        catch (InvalidOperationException ex)
        {
            SceneAccessLog.OptionsMisconfigured(logger, sceneId, ex.Message);
            return (StandardErrorHelpers.CreateUnauthorized(context, "Scene access credential is invalid."),
                SceneAccessTokenTransport.None);
        }

        switch (validation)
        {
            case EnvelopeValidationResult.Allowed:
                AuthenticationResponseCachePolicy.MarkAuthenticated(context);
                return (null, extractedTransport);
            case EnvelopeValidationResult.Expired:
                SceneAccessLog.TokenExpired(logger, sceneId);
                return (StandardErrorHelpers.CreateUnauthorized(context, "Scene access envelope has expired."),
                    SceneAccessTokenTransport.None);
            case EnvelopeValidationResult.WrongScene:
                SceneAccessLog.TokenWrongScene(logger, sceneId);
                return (StandardErrorHelpers.CreateForbidden(context, "Scene access envelope is bound to a different scene."),
                    SceneAccessTokenTransport.None);
            default:
                SceneAccessLog.TokenTampered(logger, sceneId);
                return (StandardErrorHelpers.CreateUnauthorized(context, "Scene access envelope is invalid."),
                    SceneAccessTokenTransport.None);
        }
    }

    private static async Task<IResult> ServeFromObjectOriginAsync(
        HttpContext context,
        SceneDataset scene,
        string resolvedAssetPath,
        ISceneObjectOriginReader originReader,
        TimeSpan cacheMaxAge,
        bool isProtected,
        SceneAccessTokenTransport tokenTransport,
        CancellationToken cancellationToken)
    {
        var metadata = await originReader
            .GetMetadataAsync(scene, resolvedAssetPath, cancellationToken)
            .ConfigureAwait(false);
        if (metadata is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Scene asset was not found.");
        }

        var etag = await ConfigurationResponseETag
            .ForResponseAsync(context, metadata.ETag, metadata.ContentType)
            .ConfigureAwait(false);
        SetMetadataCacheHeaders(
            context,
            etag,
            metadata.LastModifiedUtc,
            cacheMaxAge,
            isProtected,
            scene.CachePolicy,
            tokenTransport);

        var ifNoneMatch = context.Request.Headers[HeaderNames.IfNoneMatch].ToString();
        if (!context.RequestServices.GetRequiredService<IETagService>().IsModified(ifNoneMatch, etag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.ContentType = metadata.ContentType;
            context.Response.ContentLength = metadata.ContentLength;
            return Results.Empty;
        }

        await using var read = await originReader
            .OpenReadAsync(scene, resolvedAssetPath, range: null, cancellationToken)
            .ConfigureAwait(false);
        return await StreamOriginReadResultAsync(
            context,
            read,
            metadata.ContentType,
            StatusCodes.Status200OK,
            cancellationToken).ConfigureAwait(false);
    }

    private static IResult MapResolutionError(
        HttpContext context,
        SceneDataset scene,
        string assetPath,
        SceneAssetResolutionError error,
        Activity? activity,
        ILogger logger)
    {
        switch (error)
        {
            case SceneAssetResolutionError.InvalidPath:
            case SceneAssetResolutionError.OutsideRoot:
                activity?.SetTag(HonuaTelemetry.Tags.Error, true);
                activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, error.ToString());
                Log.RejectedAssetPath(logger, scene.Id, error.ToString(), assetPath);
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid scene asset path.");

            case SceneAssetResolutionError.NotFound:
            default:
                return StandardErrorHelpers.CreateNotFound(context, "Scene asset was not found.");
        }
    }

    private static string ComputeETag(FileInfo file)
        => $"\"{file.LastWriteTimeUtc.Ticks:X16}-{file.Length:X16}\"";

    private static void SetCacheHeaders(
        HttpContext context,
        string etag,
        FileInfo file,
        TimeSpan maxAge,
        bool isProtected,
        SceneCachePolicy? scenePolicy,
        SceneAccessTokenTransport tokenTransport)
        => SetMetadataCacheHeaders(context, etag, file.LastWriteTimeUtc, maxAge, isProtected, scenePolicy, tokenTransport);

    private static void SetMetadataCacheHeaders(
        HttpContext context,
        string etag,
        DateTimeOffset lastModifiedUtc,
        TimeSpan maxAge,
        bool isProtected,
        SceneCachePolicy? scenePolicy,
        SceneAccessTokenTransport tokenTransport)
    {
        var headers = context.Response.Headers;
        headers[HeaderNames.ETag] = etag;
        headers[HeaderNames.LastModified] = lastModifiedUtc.ToString("R");

        // A registered scene may pin its own cache policy (e.g. shorter
        // max-age for previews, no-store for rotated debug datasets); honor
        // that over the global default. Otherwise fall back to the configured
        // OutputCacheTtlOptions value.
        var maxAgeSeconds = scenePolicy is { } policy
            ? Math.Clamp(policy.MaxAgeSeconds, 0, int.MaxValue)
            : (int)Math.Max(0, maxAge.TotalSeconds);
        var noStore = scenePolicy?.NoStore == true;

        // Protected scenes go through the dataset access policy on every
        // request. `Cache-Control: public` would let a shared cache (CDN,
        // forward proxy) store and re-serve the body to other clients without
        // re-running the policy, so emit `private` and vary by the credential
        // transport that authorized the response. Credential-authorized
        // responses vary on both `Authorization` (Bearer / Basic-compat) and
        // `X-API-Key` because either header may have authorized the request;
        // omitting one risks a private cache reusing a response across
        // different credentials. Query-token responses vary by URL already;
        // header-token responses need `Vary: X-Honua-Token` so browser/private
        // caches do not reuse a tokenized response for a later request with a
        // different or missing header.
        if (noStore)
        {
            headers[HeaderNames.CacheControl] = "no-store";
            if (isProtected && tokenTransport is SceneAccessTokenTransport.None)
            {
                VaryHeader.AppendMissing(headers, CredentialVaryHeaders);
            }
            else if (isProtected && tokenTransport is SceneAccessTokenTransport.Header)
            {
                VaryHeader.AppendMissing(headers, BypassOutputCacheOnSceneAccessTokenPolicy.TokenHeader);
            }
        }
        else if (isProtected)
        {
            headers[HeaderNames.CacheControl] = SharedCacheGuard.NotShared;
            if (tokenTransport is SceneAccessTokenTransport.None)
            {
                VaryHeader.AppendMissing(headers, CredentialVaryHeaders);
            }
            else if (tokenTransport is SceneAccessTokenTransport.Header)
            {
                VaryHeader.AppendMissing(headers, BypassOutputCacheOnSceneAccessTokenPolicy.TokenHeader);
            }
        }
        else
        {
            SharePublicScene(context, maxAgeSeconds);
        }

        headers[HeaderNames.AcceptRanges] = "bytes";
    }

    internal static void SetDynamicSceneCacheHeaders(
        HttpContext context,
        string etag,
        TimeSpan maxAge,
        bool isProtected,
        SceneCachePolicy? scenePolicy)
    {
        var headers = context.Response.Headers;
        headers[HeaderNames.ETag] = etag;

        var maxAgeSeconds = scenePolicy is { } policy
            ? Math.Clamp(policy.MaxAgeSeconds, 0, int.MaxValue)
            : (int)Math.Max(0, maxAge.TotalSeconds);
        var noStore = scenePolicy?.NoStore == true;

        if (noStore)
        {
            headers[HeaderNames.CacheControl] = "no-store";
            if (isProtected)
            {
                VaryHeader.AppendMissing(headers, CredentialVaryHeaders);
            }
        }
        else if (isProtected)
        {
            headers[HeaderNames.CacheControl] = SharedCacheGuard.NotShared;
            VaryHeader.AppendMissing(headers, CredentialVaryHeaders);
        }
        else
        {
            SharePublicScene(context, maxAgeSeconds);
        }
    }

    // The scene's own access policy stands in for the layer access pipeline: an unprotected scene is the anonymous grant.
    private static void SharePublicScene(HttpContext context, int maxAgeSeconds)
    {
        ResponseAccessVerdict.Record(context, AccessDecision.Allowed());
        SharedCacheResponse.UseLifetime(context, SharedCacheLifetime.ForBrowserAndCdn(maxAgeSeconds));
        SharedCacheResponse.Apply(context);
    }

    private static async Task<OpenUsdSceneManifestReader.SceneDatasetRecordView?> ResolveSceneDatasetRecordViewAsync(
        HttpContext context,
        string sceneId,
        CancellationToken cancellationToken)
    {
        var registration = context.RequestServices.GetService<ISceneRegistrationService>();
        if (registration is null)
        {
            return null;
        }

        var record = await registration.GetBySceneIdAsync(sceneId, cancellationToken).ConfigureAwait(false);
        return record is null
            ? null
            : new OpenUsdSceneManifestReader.SceneDatasetRecordView(record.Extent, record.Crs);
    }

    private static string BuildSceneUrl(string baseUrl, string sceneId, string suffix)
        => Honua.Scene.SceneUrls.AbsoluteSceneUrl(baseUrl, sceneId, suffix);

    // EventIds 8404-8408 reserved here. 8401-8403 are owned by
    // Honua.Core's MonitoredCacheLog; 8410-8419 are reserved by SceneAccessLog
    // (8410-8415 in use); 8416 is owned by SceneDiscoveryEndpoints; 8430-8438
    // are owned by SceneTilesPublishExecutor.SceneGenerationLog.
    private static partial class Log
    {
        [LoggerMessage(EventId = 8404, Level = LogLevel.Warning,
            Message = "Rejected scene asset request for scene {SceneId}: {Reason} (path: {AssetPath})")]
        public static partial void RejectedAssetPath(ILogger logger, string sceneId, string reason, string assetPath);

        [LoggerMessage(EventId = 8405, Level = LogLevel.Debug,
            Message = "Serving scene asset {SceneId}/{AssetPath} as {ContentType} ({Bytes} bytes)")]
        public static partial void ServingAsset(ILogger logger, string sceneId, string assetPath, string contentType, long bytes);

        [LoggerMessage(EventId = 8406, Level = LogLevel.Information,
            Message = "Generated OpenUSD scene manifest for scene {SceneId} ({Bytes} bytes, protected: {IsProtected})")]
        public static partial void OpenUsdManifestGenerated(ILogger logger, string sceneId, int bytes, bool isProtected);

        [LoggerMessage(EventId = 8407, Level = LogLevel.Warning,
            Message = "OpenUSD scene manifest validation failed for scene {SceneId}: {Reason}")]
        public static partial void OpenUsdManifestValidationFailed(ILogger logger, string sceneId, string reason);

        [LoggerMessage(EventId = 8408, Level = LogLevel.Error,
            Message = "OpenUSD scene manifest export failed for scene {SceneId}.")]
        public static partial void OpenUsdManifestFailed(ILogger logger, string sceneId, Exception exception);
    }
}

internal static class SceneTelemetry
{
    public const string Protocol = "Scene-3DTiles";
    public const string SceneIdTag = "honua.scene.id";
    public const string AssetPathTag = "honua.scene.asset_path";
    public const string ProtectedTag = "honua.scene.protected";
    public const string ResultSizeTag = "honua.scene.result_size_bytes";
    public const string ValidationFailureTag = "honua.scene.validation_failure";
    public const string OperationTileset = "scene.tileset";
    public const string OperationAsset = "scene.asset";
    public const string OperationOpenUsdManifest = "scene.openusd.manifest";
    public const string ProtocolOpenUsd = "openusd";
}
