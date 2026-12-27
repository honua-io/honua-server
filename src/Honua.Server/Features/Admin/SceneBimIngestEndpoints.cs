// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Configuration;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Bim;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Scene;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin;

internal static partial class SceneBimIngestEndpoints
{
    private const string TagAdmin = "Admin";
    private const string TagScenes = "Scene Ingest";

    public static IEndpointRouteBuilder MapSceneBimIngestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var inspector = endpoints.ServiceProvider.GetService<IServiceProviderIsService>();
        if (inspector is not null && !inspector.IsService(typeof(CityGmlScenePublishExecutor)))
        {
            return endpoints;
        }

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/scenes/ingest")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags(TagAdmin, TagScenes)
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        _ = group.MapPost("/citygml", HandleIngestCityGml)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithName("IngestCityGmlScene")
            .WithSummary("Ingest a CityGML document into a servable Building Scene Layer tileset (Enterprise).")
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<CityGmlIngestResponse>(StatusCodes.Status201Created)
            .Produces<SceneJobAcceptedResponse>(StatusCodes.Status202Accepted)
            .EnforceSceneJobBudget()
            .AcceptStagedUpload()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithMetadata(StreamedUploadEndpointMetadata.Instance)
            .DisableAntiforgery();

        return endpoints;
    }

    private static async Task<IResult> HandleIngestCityGml(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<SceneBimIngestEndpointsLogCategory>>();

        // Enterprise gate first: an authenticated non-Enterprise operator gets a
        // 402 with an upgrade message before any document is read.
        var gateError = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.SceneBimIngestKey, "CityGML/BIM Scene Ingest", logger);
        if (gateError is not null)
        {
            return gateError;
        }

        if (!context.Request.HasFormContentType)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                "Request must be multipart/form-data with a 'file' or 'stagedReference' field naming the CityGML document.");
        }

        var limit = new SceneUploadLimit(SceneSourceKind.CityGml, ImportPayloadSize.MaxSceneCityGmlBytes);
        var (form, formError) = await SceneUploadReader.AdmitAndReadFormAsync(context, limit, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return formError!;
        }

        var (source, sourceError) = await SceneIngestSource.ResolveAsync(context, form, new SceneIngestInput(limit, "CityGML document")).ConfigureAwait(false);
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

        var asyncRequested = SceneIngestRequestHelpers.IsAsyncRequested(context, form);
        if (asyncRequested && !SceneIngestRequestHelpers.IsExperimentalAsyncEnabled(context))
        {
            return SceneIngestRequestHelpers.CreateAsyncDisabledResult(context);
        }

        var readContent = asyncRequested
            ? await source.OpenForQueuedJobAsync(context).ConfigureAwait(false)
            : await source.ReadDuringRequestAsync(context).ConfigureAwait(false);

        var request = new CityGmlSceneIngestRequest(
            Document: [],
            SceneId: NullIfBlank(form["sceneId"]),
            DisplayName: NullIfBlank(form["displayName"]),
            Description: NullIfBlank(form["description"]),
            EditionGate: NullIfBlank(form["editionGate"]),
            CacheMaxAgeSeconds: cacheMaxAge,
            RequiresAuth: requiresAuth ?? false,
            CreatedBy: context.User.Identity?.Name);

        if (asyncRequested)
        {
            var asyncBaseUrl = BaseUrlResolver.GetBaseUrl(context);
            var job = SceneIngestRequestHelpers.SubmitAdmittedJob(
                context,
                new SceneJobSubmission { SourceKind = SceneSourceKind.CityGml, RequestedSceneId = request.SceneId, DisplayName = request.DisplayName, BaseUrl = asyncBaseUrl },
                work: async (services, ct) =>
                {
                    var scopedExecutor = services.GetRequiredService<CityGmlScenePublishExecutor>();
                    var content = await readContent(services, ct).ConfigureAwait(false);
                    var asyncOutcome = await scopedExecutor.IngestAsync(request with { Document = content }, ct).ConfigureAwait(false);
                    return new SceneJobExecutionResult(
                        asyncOutcome.SceneId,
                        TileCount: asyncOutcome.TileCount,
                        FileCount: asyncOutcome.TileCount + 1,
                        ByteSize: null,
                        Warnings: asyncOutcome.Warnings);
                });
            return SceneIngestRequestHelpers.CreateAcceptedJobResult(context, job);
        }

        try
        {
            var executor = context.RequestServices.GetRequiredService<CityGmlScenePublishExecutor>();
            var content = await readContent(context.RequestServices, cancellationToken).ConfigureAwait(false);
            var outcome = await executor.IngestAsync(request with { Document = content }, cancellationToken).ConfigureAwait(false);
            await InvalidateSceneCacheAsync(context, outcome.SceneId, logger, cancellationToken).ConfigureAwait(false);

            var baseUrl = BaseUrlResolver.GetBaseUrl(context);
            var tilesetUrl = string.Concat(
                baseUrl.AsSpan().TrimEnd('/'),
                "/scenes/".AsSpan(),
                outcome.SceneId.AsSpan(),
                "/tileset.json".AsSpan());

            var response = new CityGmlIngestResponse
            {
                SceneId = outcome.SceneId,
                TilesetUrl = tilesetUrl,
                BuildingCount = outcome.BuildingCount,
                SurfaceCount = outcome.SurfaceCount,
                TileCount = outcome.TileCount,
                Disciplines = outcome.Disciplines.ToArray(),
                BoundingRegionDegrees = outcome.BoundsDegrees,
                Warnings = outcome.Warnings.ToArray()
            };

            SceneBimIngestLog.IngestCompleted(
                logger, outcome.SceneId, outcome.BuildingCount, outcome.SurfaceCount);

            return Results.Json(
                response,
                SceneBimIngestJsonContext.Default.CityGmlIngestResponse,
                statusCode: StatusCodes.Status201Created);
        }
        catch (CityGmlFormatException fex)
        {
            SceneBimIngestLog.IngestRejected(logger, fex.Code, fex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                $"{fex.Code}: {fex.Message}");
        }
        catch (ValidationException vex)
        {
            SceneBimIngestLog.IngestRejected(logger, "VALIDATION", vex.Message);
            var (status, detail) = ClassifyValidationError(vex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(context, status, detail);
        }
        catch (SceneOutputUnwritableException ex)
        {
            SceneBimIngestLog.IngestFailed(logger, ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                $"{ex.Code}: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        // Intentional catch-all request-handling boundary: this is the CityGML/BIM
        // ingest endpoint; the failure is logged and mapped to a generic error
        // response below.
        catch (Exception ex) when (ex is not OutOfMemoryException && !SceneJobBudgetFilter.HasOwnResponse(ex))
        {
            SceneBimIngestLog.IngestFailed(logger, ex);
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status500InternalServerError,
                "Failed to ingest CityGML document.");
        }
    }

    private static (int Status, string Detail) ClassifyValidationError(string message)
    {
        if (message.StartsWith($"{SceneGenerationErrorCodes.SceneRegistrationConflict}:", StringComparison.Ordinal))
        {
            return (StatusCodes.Status409Conflict, message);
        }
        return (StatusCodes.Status400BadRequest, message);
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
        // Intentional catch-all: cache invalidation is a best-effort side effect
        // of the ingest; a failure here must not fail the ingest request that
        // already succeeded.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SceneBimIngestLog.CacheInvalidationFailed(logger, sceneId, ex);
        }
    }

    internal sealed class SceneBimIngestEndpointsLogCategory;

    internal static partial class SceneBimIngestLog
    {
        [LoggerMessage(EventId = 8460, Level = LogLevel.Information,
            Message = "CityGML ingest request completed: scene {SceneId}, buildings {BuildingCount}, surfaces {SurfaceCount}")]
        public static partial void IngestCompleted(ILogger logger, string sceneId, int buildingCount, int surfaceCount);

        [LoggerMessage(EventId = 8461, Level = LogLevel.Warning,
            Message = "CityGML ingest request rejected: code {Code}, reason {Reason}")]
        public static partial void IngestRejected(ILogger logger, string code, string reason);

        [LoggerMessage(EventId = 8462, Level = LogLevel.Error,
            Message = "CityGML ingest request failed unexpectedly.")]
        public static partial void IngestFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 8463, Level = LogLevel.Warning,
            Message = "CityGML ingest scene cache invalidation failed for scene {SceneId}; subsequent reads may serve stale content until cache expires.")]
        public static partial void CacheInvalidationFailed(ILogger logger, string sceneId, Exception exception);
    }
}
