// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.PointCloud;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Scene;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Scene;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin;

internal static partial class ScenePointCloudIngestEndpoints
{
    private const string TagAdmin = "Admin";
    private const string DecompressionErrorCode = "PCLOUD_DECOMPRESS";
    private const string TagScenes = "Scene Ingest";

    public static IEndpointRouteBuilder MapScenePointCloudIngestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var inspector = endpoints.ServiceProvider.GetService<IServiceProviderIsService>();
        if (inspector is not null && !inspector.IsService(typeof(PointCloudScenePublishExecutor)))
        {
            return endpoints;
        }

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/scenes/ingest")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags(TagAdmin, TagScenes)
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        _ = group.MapPost("/pointcloud", HandleIngestPointCloud)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithName("IngestPointCloudScene")
            .WithSummary("Ingest a point cloud as 3D Tiles or direct COPC (Enterprise).")
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<PointCloudIngestResponse>(StatusCodes.Status201Created)
            .Produces<SceneJobAcceptedResponse>(StatusCodes.Status202Accepted)
            .EnforceSceneJobBudget()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .DisableAntiforgery();

        return endpoints;
    }

    private static async Task<IResult> HandleIngestPointCloud(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<ScenePointCloudIngestEndpointsLogCategory>>();

        // Enterprise gate first: an authenticated non-Enterprise operator gets a
        // 402 with an upgrade message before any document is read.
        var gateError = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.ScenePointCloudIngestKey, "Point Cloud Scene Ingest", logger);
        if (gateError is not null)
        {
            return gateError;
        }

        if (!context.Request.HasFormContentType)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                "Request must be multipart/form-data with a 'file' or 'stagedReference' field naming the LAS point cloud.");
        }

        var limit = new SceneUploadLimit(SceneSourceKind.PointCloud, ImportPayloadSize.MaxScenePointCloudBytes);
        var (form, formError) = await SceneUploadReader.AdmitAndReadFormAsync(context, limit, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return formError!;
        }

        var (source, sourceError) = await SceneIngestSource.ResolveAsync(context, form, new SceneIngestInput(limit, "LAS point cloud")).ConfigureAwait(false);
        if (source is null)
        {
            return sourceError!;
        }

        var cacheMaxAgeResult = SceneIngestFormHelpers.ParseOptionalInt(form, "cacheMaxAgeSeconds");
        if (!cacheMaxAgeResult.IsValid)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, cacheMaxAgeResult.Error!);
        }

        var requiresAuthResult = SceneIngestFormHelpers.ParseOptionalBool(form, "requiresAuth");
        if (!requiresAuthResult.IsValid)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, requiresAuthResult.Error!);
        }

        var cacheMaxAge = cacheMaxAgeResult.Value;
        var requiresAuth = requiresAuthResult.Value;
        if (!TryParseSourceCrs(form, out var sourceCrs, out var crsError))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, crsError!);
        }
        if (!TryParseSourceEpsg(form, out var sourceEpsg, out var epsgError))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, epsgError!);
        }

        var asyncRequested = SceneIngestRequestHelpers.IsAsyncRequested(context, form);
        if (asyncRequested && !SceneIngestRequestHelpers.IsExperimentalAsyncEnabled(context))
        {
            return SceneIngestRequestHelpers.CreateAsyncDisabledResult(context);
        }

        var requestedFormat = SceneServingFormat.ThreeDTiles;
        var rawServingFormat = NullIfBlank(form["servingFormat"]);
        if (rawServingFormat is not null &&
            (!SceneServingProjection.TryParseServingFormat(rawServingFormat, out requestedFormat)
             || requestedFormat is not (SceneServingFormat.ThreeDTiles or SceneServingFormat.Copc)))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                $"Unsupported point-cloud servingFormat '{rawServingFormat}'. Allowed: 3d-tiles, copc.");
        }

        if (asyncRequested && requestedFormat == SceneServingFormat.Copc)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "Direct COPC ingest requires synchronous execution.");
        }

        var budget = context.RequestServices.GetRequiredService<SceneJobBudget>();
        var readsInJob = asyncRequested && source.IsStaged;
        var document = readsInJob ? null : await source.ReadAsync(budget, cancellationToken).ConfigureAwait(false);

        if (requestedFormat == SceneServingFormat.Copc)
        {
            return await HandleDirectCopcIngestAsync(
                context,
                form,
                document!,
                cacheMaxAge,
                requiresAuth ?? false,
                logger,
                cancellationToken).ConfigureAwait(false);
        }

        var request = new PointCloudSceneIngestRequest(
            Source: document ?? [],
            SourceCrs: sourceCrs,
            SceneId: NullIfBlank(form["sceneId"]),
            DisplayName: NullIfBlank(form["displayName"]),
            Description: NullIfBlank(form["description"]),
            EditionGate: NullIfBlank(form["editionGate"]),
            CacheMaxAgeSeconds: cacheMaxAge,
            RequiresAuth: requiresAuth ?? false,
            CreatedBy: context.User.Identity?.Name);

        var preparation = new PointCloudPreparation(source, context.User, sourceEpsg, logger);
        if (!readsInJob)
        {
            try
            {
                request = await PrepareForTilingAsync(context.RequestServices, request, preparation, cancellationToken).ConfigureAwait(false);
            }
            catch (PointCloudDecompressionException dex)
            {
                ScenePointCloudIngestLog.IngestRejected(logger, DecompressionErrorCode, dex.Message);
                return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                    $"Point-cloud decompression failed: {dex.Message}");
            }
        }

        if (asyncRequested)
        {
            var asyncBaseUrl = BaseUrlResolver.GetBaseUrl(context);
            var job = SceneIngestRequestHelpers.SubmitAdmittedJob(
                context,
                new SceneJobSubmission { SourceKind = SceneSourceKind.PointCloud, RequestedSceneId = request.SceneId, DisplayName = request.DisplayName, BaseUrl = asyncBaseUrl },
                work: async (services, ct) =>
                {
                    var scopedExecutor = services.GetRequiredService<PointCloudScenePublishExecutor>();
                    var jobRequest = readsInJob
                        ? await ReadInJobAsync(services, request, preparation, ct).ConfigureAwait(false)
                        : request;
                    var asyncOutcome = await scopedExecutor.IngestAsync(jobRequest, ct).ConfigureAwait(false);
                    return new SceneJobExecutionResult(
                        asyncOutcome.SceneId,
                        TileCount: asyncOutcome.TileCount,
                        FileCount: asyncOutcome.TileCount + 1,
                        ByteSize: null,
                        Warnings: Array.Empty<string>());
                });
            return SceneIngestRequestHelpers.CreateAcceptedJobResult(context, job);
        }

        try
        {
            var executor = context.RequestServices.GetRequiredService<PointCloudScenePublishExecutor>();
            var outcome = await executor.IngestAsync(request, cancellationToken).ConfigureAwait(false);
            await InvalidateSceneCacheAsync(context, outcome.SceneId, logger, cancellationToken).ConfigureAwait(false);

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var tilesetUrl = string.Concat(
                baseUrl.AsSpan().TrimEnd('/'),
                "/scenes/".AsSpan(),
                outcome.SceneId.AsSpan(),
                "/tileset.json".AsSpan());

            var response = new PointCloudIngestResponse
            {
                SceneId = outcome.SceneId,
                TilesetUrl = tilesetUrl,
                PointCount = outcome.PointCount,
                TileCount = outcome.TileCount,
                HasColor = outcome.HasColor,
                BoundingRegionDegrees = outcome.BoundsDegrees
            };

            ScenePointCloudIngestLog.IngestCompleted(
                logger, outcome.SceneId, outcome.PointCount, outcome.TileCount);

            return Results.Json(
                response,
                ScenePointCloudIngestJsonContext.Default.PointCloudIngestResponse,
                statusCode: StatusCodes.Status201Created);
        }
        catch (LasFormatException fex)
        {
            ScenePointCloudIngestLog.IngestRejected(logger, fex.Code, fex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                $"{fex.Code}: {fex.Message}");
        }
        catch (ValidationException vex)
        {
            ScenePointCloudIngestLog.IngestRejected(logger, "VALIDATION", vex.Message);
            var (status, detail) = ClassifyValidationError(vex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, status, detail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        // Intentional catch-all: this is the request-handling boundary for the LAS point-cloud
        // ingest endpoint; the failure is logged and mapped to a generic error response.
        catch (Exception ex) when (ex is not OutOfMemoryException && !SceneJobBudgetFilter.HasOwnResponse(ex))
        {
            ScenePointCloudIngestLog.IngestFailed(logger, ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to ingest LAS point cloud.");
        }
    }

    private readonly record struct PointCloudPreparation(
        SceneIngestSource Upload, ClaimsPrincipal User, string? SourceEpsg, ILogger Logger);

    private static async Task<PointCloudSceneIngestRequest> ReadInJobAsync(
        IServiceProvider services,
        PointCloudSceneIngestRequest request,
        PointCloudPreparation preparation,
        CancellationToken cancellationToken)
    {
        var document = await preparation.Upload.ReadInJobAsync(services.GetRequiredService<SceneJobBudget>(), cancellationToken).ConfigureAwait(false);
        try
        {
            return await PrepareForTilingAsync(services, request with { Source = document }, preparation, cancellationToken).ConfigureAwait(false);
        }
        catch (PointCloudDecompressionException dex)
        {
            throw new ValidationException($"{DecompressionErrorCode}: Point-cloud decompression failed: {dex.Message}");
        }
    }

    // The managed reader cannot tile a compressed (LAZ/COPC) buffer or a projected source CRS, so the
    // out-of-tree pcloud.translate worker turns those into uncompressed, geographic (EPSG:4979) LAS first.
    // Without a registered decompressor the managed reader rejects them with the documented 400.
    private static async Task<PointCloudSceneIngestRequest> PrepareForTilingAsync(
        IServiceProvider services,
        PointCloudSceneIngestRequest request,
        PointCloudPreparation preparation,
        CancellationToken cancellationToken)
    {
        var budget = services.GetRequiredService<SceneJobBudget>();
        var isCompressed = PointCloudCompressionDetector.IsCompressed(request.Source);
        if ((isCompressed || preparation.SourceEpsg is not null)
            && services.GetService<IPointCloudDecompressorFactory>() is { } factory)
        {
            EnsureDecompressedSizeFits(budget, request.Source);
            var decompressor = factory.Create(preparation.User);
            ScenePointCloudIngestLog.DecompressionDispatched(preparation.Logger, isCompressed, preparation.SourceEpsg ?? "<none>");
            var document = await budget.PrepareAsync(
                token => decompressor.DecompressAsync(request.Source, preparation.SourceEpsg, token), cancellationToken).ConfigureAwait(false);

            // The worker's EPSG:4979 output is longitude-first only when it reprojected; otherwise
            // decompression is verbatim and the caller's axis-order hint still applies.
            request = request with
            {
                Source = document,
                SourceCrs = preparation.SourceEpsg is null ? request.SourceCrs : PointCloudSourceCrs.GeographicLonLat,
            };
        }

        // Decompression can grow the source far past the size the request declared.
        await budget.RenewAdmittedAsync(
            new SceneJobSource(SceneSourceKind.PointCloud, request.Source.LongLength), cancellationToken).ConfigureAwait(false);
        return request;
    }

    private static async Task<IResult> HandleDirectCopcIngestAsync(
        HttpContext context,
        IFormCollection form,
        byte[] document,
        int? cacheMaxAge,
        bool requiresAuth,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!LasPointCloudReader.TryReadCopcInfo(document, out _, out var copcError))
        {
            if (PointCloudCompressionDetector.HasLasfSignature(document))
            {
                ScenePointCloudIngestLog.IngestRejected(logger, "COPC_CONVERSION_REQUIRED", copcError);
                return ProblemDetailsHelpers.CreateAdminProblem(
                    context,
                    StatusCodes.Status409Conflict,
                    $"Untiled LAS/LAZ cannot be registered directly as COPC without conversion: {copcError}");
            }

            ScenePointCloudIngestLog.IngestRejected(logger, SceneGenerationErrorCodes.ModelAssetInvalid, copcError);
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                $"{SceneGenerationErrorCodes.ModelAssetInvalid}: {copcError}");
        }

        var request = new CopcSceneIngestRequest(
            Source: document,
            SceneId: NullIfBlank(form["sceneId"]),
            DisplayName: NullIfBlank(form["displayName"]),
            Description: NullIfBlank(form["description"]),
            EditionGate: NullIfBlank(form["editionGate"]),
            CacheMaxAgeSeconds: cacheMaxAge,
            RequiresAuth: requiresAuth,
            CreatedBy: context.User.Identity?.Name);

        return await ExecuteDirectCopcIngestAsync(
            context,
            new DirectCopcIngestInvocation(request, logger, cancellationToken))
            .ConfigureAwait(false);
    }

    private readonly record struct DirectCopcIngestInvocation(
        CopcSceneIngestRequest Request,
        ILogger Logger,
        CancellationToken CancellationToken);

    private static async Task<IResult> ExecuteDirectCopcIngestAsync(
        HttpContext context,
        DirectCopcIngestInvocation invocation)
    {
        var (request, logger, cancellationToken) = invocation;
        var executor = context.RequestServices.GetRequiredService<CopcScenePublishExecutor>();
        try
        {
            var outcome = await executor.IngestAsync(request, cancellationToken).ConfigureAwait(false);
            await InvalidateSceneCacheAsync(context, outcome.SceneId, logger, cancellationToken).ConfigureAwait(false);
            return BuildCopcIngestResponse(context, outcome);
        }
        catch (LasFormatException fex)
        {
            ScenePointCloudIngestLog.IngestRejected(logger, fex.Code, fex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                $"{fex.Code}: {fex.Message}");
        }
        catch (ValidationException vex)
        {
            var (status, detail) = ClassifyValidationError(vex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, status, detail);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        // Intentional catch-all: request-handling boundary for direct COPC ingest.
        catch (Exception ex) when (ex is not OutOfMemoryException && !SceneJobBudgetFilter.HasOwnResponse(ex))
        {
            ScenePointCloudIngestLog.IngestFailed(logger, ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to ingest COPC point cloud.");
        }
    }

    private static IResult BuildCopcIngestResponse(HttpContext context, CopcSceneIngestOutcome outcome)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var copcUrl = SceneUrls.AbsoluteCopcUrl(baseUrl, outcome.SceneId);
        var response = new PointCloudIngestResponse
        {
            SceneId = outcome.SceneId,
            TilesetUrl = string.Empty,
            CopcUrl = copcUrl,
            ServingFormat = SceneServingProjection.CopcWireFormat,
            ContentKind = SceneServingProjection.PointCloudWireContentKind,
            PointCount = outcome.CopcInfo.PointCount > int.MaxValue ? int.MaxValue : (int)outcome.CopcInfo.PointCount,
            TileCount = 1,
            HasColor = outcome.CopcInfo.HasColor
        };

        return Results.Json(
            response,
            ScenePointCloudIngestJsonContext.Default.PointCloudIngestResponse,
            statusCode: StatusCodes.Status201Created);
    }

    private static (int Status, string Detail) ClassifyValidationError(string message)
    {
        if (message.StartsWith($"{SceneGenerationErrorCodes.SceneRegistrationConflict}:", StringComparison.Ordinal))
        {
            return (StatusCodes.Status409Conflict, message);
        }
        return (StatusCodes.Status400BadRequest, message);
    }

    private static bool TryParseSourceCrs(IFormCollection form, out PointCloudSourceCrs value, out string? error)
    {
        // Default to longitude/latitude axis order when unspecified, matching the
        // request record default. The accepted values mirror the geographic axis
        // orders the v1 executor supports.
        value = PointCloudSourceCrs.GeographicLonLat;
        error = null;
        var raw = form["sourceCrsAxisOrder"];
        if (raw.Count == 0 || string.IsNullOrWhiteSpace(raw[0]))
        {
            return true;
        }
        switch (raw[0]!.Trim().ToLowerInvariant())
        {
            case "lonlat":
            case "longlat":
            case "xy":
                value = PointCloudSourceCrs.GeographicLonLat;
                return true;
            case "latlon":
            case "latlong":
            case "yx":
                value = PointCloudSourceCrs.GeographicLatLon;
                return true;
            default:
                error = "sourceCrsAxisOrder must be 'lonlat' or 'latlon'.";
                return false;
        }
    }

    private static readonly HashSet<string> GeographicSrsTokens =
        new(StringComparer.OrdinalIgnoreCase) { "EPSG:4326", "EPSG:4979", "OGC:CRS84", "EPSG:4269" };

    private static bool TryParseSourceEpsg(IFormCollection form, out string? value, out string? error)
    {
        value = null;
        error = null;
        var raw = form["sourceEpsg"];
        if (raw.Count == 0 || string.IsNullOrWhiteSpace(raw[0]))
        {
            return true;
        }

        var token = raw[0]!.Trim();

        // Bare positive integer EPSG code -> EPSG:<code>.
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg))
        {
            if (epsg <= 0)
            {
                error = "sourceEpsg must be a positive EPSG code.";
                return false;
            }
            token = string.Create(CultureInfo.InvariantCulture, $"EPSG:{epsg}");
        }
        else
        {
            var parts = token.Split(':', 2);
            if (parts.Length != 2
                || parts[0].Length is 0 or > 16 || !parts[0].All(char.IsLetterOrDigit)
                || parts[1].Length is 0 or > 16 || !parts[1].All(char.IsLetterOrDigit))
            {
                error = "sourceEpsg must be a positive EPSG code or an 'AUTHORITY:CODE' token (e.g. 'EPSG:32610').";
                return false;
            }
            token = string.Concat(parts[0].ToUpperInvariant(), ":", parts[1].ToUpperInvariant());
        }

        // A geographic source needs no reprojection: leave the token null so the
        // dispatch only engages for projected sources (or compressed buffers).
        value = GeographicSrsTokens.Contains(token) ? null : token;
        return true;
    }

    // Decompression can grow the source far past its upload size, so the size the header declares is
    // checked before any worker is asked to produce it.
    private static void EnsureDecompressedSizeFits(SceneJobBudget budget, byte[] document)
    {
        if (LasPublicHeader.TryProjectUncompressedBytes(document, out var projected)
            && projected > (ulong)budget.MaxSourceBytes)
        {
            throw budget.RefuseSource(
                SceneSourceKind.PointCloud, budget.MaxSourceBytes, (long)Math.Min(projected, long.MaxValue));
        }
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static async Task InvalidateSceneCacheAsync(
        HttpContext context,
        string sceneId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var invalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (invalidator is null)
        {
            return;
        }
        try
        {
            await invalidator.InvalidateSceneAsync(sceneId, cancellationToken).ConfigureAwait(false);
        }
        // Intentional catch-all: cache invalidation is a best-effort follow-up to a
        // successful ingest; a failure here must not fail the ingest response itself.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ScenePointCloudIngestLog.CacheInvalidationFailed(logger, sceneId, ex);
        }
    }

    internal sealed class ScenePointCloudIngestEndpointsLogCategory;

    internal static partial class ScenePointCloudIngestLog
    {
        [LoggerMessage(EventId = 8480, Level = LogLevel.Information,
            Message = "Point-cloud ingest request completed: scene {SceneId}, points {PointCount}, tiles {TileCount}")]
        public static partial void IngestCompleted(ILogger logger, string sceneId, int pointCount, int tileCount);

        [LoggerMessage(EventId = 8481, Level = LogLevel.Warning,
            Message = "Point-cloud ingest request rejected: code {Code}, reason {Reason}")]
        public static partial void IngestRejected(ILogger logger, string code, string reason);

        [LoggerMessage(EventId = 8482, Level = LogLevel.Error,
            Message = "Point-cloud ingest request failed unexpectedly.")]
        public static partial void IngestFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 8483, Level = LogLevel.Warning,
            Message = "Point-cloud ingest scene cache invalidation failed for scene {SceneId}; subsequent reads may serve stale content until cache expires.")]
        public static partial void CacheInvalidationFailed(ILogger logger, string sceneId, Exception exception);

        [LoggerMessage(EventId = 8484, Level = LogLevel.Information,
            Message = "Point-cloud ingest dispatched out-of-tree decompression: compressed={Compressed}, sourceEpsg={SourceEpsg}")]
        public static partial void DecompressionDispatched(ILogger logger, bool compressed, string sourceEpsg);
    }
}
