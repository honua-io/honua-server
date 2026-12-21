// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Capabilities;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Realtime;
using Honua.Server.Features.Admin;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    private const int SubscriptionBboxSrid = 4326;
    private const string WebSocketTransport = "WebSocket";
    private const string SseTransport = "SSE";
    private const int BaselineGuidanceMaxProbeFeatures = 5000;
    private static readonly TimeSpan BaselineGuidanceLookupBudget = TimeSpan.FromSeconds(1);

    public static void MapFeatureStreamEndpoints(
        this IEndpointRouteBuilder endpoints,
        ServerSurfacePlaneSelection? surfacePlane = null)
    {
        var plane = surfacePlane ?? ServerSurfacePlaneSelection.All;

        if (plane.IncludesPublic)
        {
            MapPublicFeatureStreamEndpoints(endpoints);
        }

        if (plane.IncludesAdmin)
        {
            MapAdminFeatureStreamEndpoints(endpoints);
        }
    }

    private static void MapPublicFeatureStreamEndpoints(IEndpointRouteBuilder endpoints)
    {
        var streamGroup = endpoints.MapGroup("/api/v{version:apiVersion}/streaming")
            // Opt-in Experimental: streams deliver from the PostgreSQL event log; several nodes need the cross-node provider.
            .WithCapabilityGate("realtime.feature-streams")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Streaming");

        streamGroup.MapGet("/features", HandleFeatureStream)
            .AddEndpointFilter<LiveStreamAuthorizationFilter>()
            .WithMetadata(new AllowAnonymousLiveStreamMetadata())
            .WithDisplayName("Stream Feature Changes")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .WithMetadata(LongLivedStreamEndpointMetadata.Instance)
            .WithMetadata(WebSocketEndpointMetadata.Instance)
            .WithDescription("Opens a WebSocket or SSE stream of real-time feature-change events. " +
                             "WebSocket: send Upgrade header. SSE: send Accept: text/event-stream. " +
                             "Query params: cursor (resume from cursor), clientLabel, serviceId, " +
                             "layerIds/layers (comma-separated layer filter), bbox (WGS84; requires exactly one layer), filter, filter-lang, " +
                             "mode (delta = change-only, default; snapshot = snapshot-then-delta, requires an explicit layer scope).")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status402PaymentRequired)
            .AllowAnonymous();

        streamGroup.MapGet("/features/capabilities", HandleCapabilities)
            .WithDisplayName("Get Feature Stream Capabilities")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .WithDescription("Returns edition-aware feature-stream transport, filter, replay, and per-layer capability metadata.")
            .Produces<ApiResponse<FeatureStreamCapabilitiesResponse>>()
            .AllowAnonymous();
    }

    private static void MapAdminFeatureStreamEndpoints(IEndpointRouteBuilder endpoints)
    {
        // Admin endpoints for session visibility
        var adminGroup = endpoints.MapGroup("/api/v{version:apiVersion}/admin/streaming/features")
            .WithCapabilityGate("realtime.feature-streams")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Streaming")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        adminGroup.MapGet("/sessions", HandleListSessions)
            .WithDisplayName("List Feature Stream Sessions")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<ApiResponse<FeatureStreamStatusResponse>>();

        adminGroup.MapDelete("/sessions/{sessionId:guid}", HandleDisconnectSession)
            .WithDisplayName("Disconnect Feature Stream Session")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Delete]))
            .Produces<ApiResponse<object>>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> HandleFeatureStream(
        [FromServices] FeatureStreamDependencies deps,
        ILogger<FeatureStreamEndpointsLog> logger,
        HttpContext context)
    {
        // Determine transport from request headers.
        var isWebSocket = context.WebSockets.IsWebSocketRequest;
        var accept = context.Request.Headers.Accept.ToString();
        var acceptsSse = accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
        if (!isWebSocket && !acceptsSse)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "WebSocket upgrade or Accept: text/event-stream header required.");
        }

        var editionError = RequireProEdition(deps, context, logger);
        if (editionError is not null)
        {
            return editionError;
        }

        // Parse and validate subscription filters before accepting the connection.
        var filterResult = await ParseSubscriptionFilterAsync(deps, logger, context).ConfigureAwait(false);
        if (filterResult.Error is not null)
        {
            return filterResult.Error;
        }

        var isAdmin = IsAdmin(context.User);
        if (!filterResult.HasSubscription && (!isWebSocket || isAdmin))
        {
            var adminError = RequireAdminForUnfilteredStream(context);
            if (adminError is not null)
            {
                return adminError;
            }
        }

        // Reserve capacity before snapshot preflight. The preflight can read from backing
        // storage, so admitting the session afterwards would let rejected callers consume
        // unbounded storage work outside MaxConcurrentSessions.
        var addDefaultSubscription = !isWebSocket || filterResult.HasSubscription || isAdmin;
        using var realtime = RealtimeStreamAdmission.TryOpen(context, RealtimeFamily.Features,
            isWebSocket ? RealtimeStreamAdmission.WebSocketTransport : RealtimeStreamAdmission.SseTransport);
        if (realtime is null)
        {
            return RealtimeStreamAdmission.Draining(context);
        }

        var session = deps.SessionManager.TryCreateSession(
            isWebSocket ? WebSocketTransport : SseTransport,
            NullIfEmpty(context.Request.Query["clientLabel"].ToString()),
            filterResult.Filter,
            addDefaultSubscription,
            ResolveAdmissionPartition(context));
        if (session is null)
        {
            return CreateSessionLimitExceeded(context);
        }

        using var sessionLease = session;
        session.AttachLifecycle(realtime);
        if (context.Features.Get<LiveStreamPolicyRefreshFeature>() is { } livePolicy)
        {
            livePolicy.SetRefresh(ct => deps.SessionManager.RefreshSessionSecurityAsync(session.SessionId, ct));
            await RevalidateAdmissionAsync(context, livePolicy, context.RequestAborted).ConfigureAwait(false);
        }


        // Snapshot servability is decided here, ahead of the transport handshake: it is the last
        // point at which an unservable baseline can still be reported as a typed problem document
        // rather than as a dead stream.
        var snapshotError = await ValidateSnapshotServabilityAsync(
            deps,
            logger,
            context,
            // A WebSocket upgrade wins even when its request also advertises SSE.
            isSse: !isWebSocket,
            filterResult.Mode,
            filterResult.Filter).ConfigureAwait(false);
        if (snapshotError is not null)
        {
            return snapshotError;
        }

        if (isWebSocket)
        {
            await HandleWebSocketStream(
                deps,
                logger,
                context,
                session,
                filterResult.Filter,
                addDefaultSubscription,
                announceInitialSubscription: filterResult.HasSubscription,
                filterResult.Mode).ConfigureAwait(false);
            return Results.Empty;
        }

        await HandleSseStream(
            deps,
            logger,
            context,
            session,
            filterResult.Filter,
            filterResult.Mode).ConfigureAwait(false);
        await WriteSseServiceRestartAsync(context, session).ConfigureAwait(false);
        return Results.Empty;
    }

    private static async Task<IResult> HandleCapabilities(
        [FromServices] FeatureStreamDependencies deps,
        [FromServices] DeploymentIdentity deploymentIdentity,
        [FromServices] Conformance.FeatureStreamConformanceRunRegistry conformance,
        HttpContext context)
    {
        var options = deps.Options.Value;
        var streamDecision = LicenseGate.CheckEntitlement(
            context.RequestServices,
            "streaming.feature-subscriptions");
        var edition = streamDecision.Edition;
        var enabled = streamDecision.IsActive;
        var snapshot = await deps.MetadataV2GraphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var visibleLayerList = new List<StreamLayerDescriptor>();
        foreach (var layer in ResolveAllStreamLayers(snapshot))
        {
            if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context,
                    layer.Resource,
                    layer.Service,
                    AuthorizationOperation.Query,
                    context.RequestAborted).ConfigureAwait(false)
                && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context,
                    layer.Resource,
                    context.RequestAborted).ConfigureAwait(false) is { } callerResource)
            {
                visibleLayerList.Add(layer with { Resource = callerResource });
            }
        }

        var visibleLayers = visibleLayerList.ToArray();
        using var baselineBudget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        baselineBudget.CancelAfter(BaselineGuidanceLookupBudget);
        var logger = context.RequestServices.GetRequiredService<ILogger<FeatureStreamEndpointsLog>>();
        var layerCapabilities = new List<FeatureStreamLayerCapability>(visibleLayers.Length);
        foreach (var layer in visibleLayers)
        {
            string[]? temporalFieldNames = null;
            var temporalFields = layer.Resource.ReadTemporalFields();
            var configuredFields = new[] { temporalFields.StartTimeField, temporalFields.EndTimeField }
                .Where(field => !string.IsNullOrWhiteSpace(field))
                .Select(field => field!)
                .ToArray();
            temporalFieldNames = configuredFields is { Length: > 0 } ? configuredFields : null;
            var supportsTemporalFilters = TemporalExtentHelpers.HasOptInTemporalFields(layer.Resource);
            var srid = layer.Resource.ReadSrid() ?? 4326;

            layerCapabilities.Add(new FeatureStreamLayerCapability
            {
                LayerId = layer.LayerId,
                Name = layer.Resource.Metadata.Name,
                CanSubscribe = enabled,
                CanCompleteBaseline = enabled
                    ? await ProbeBaselineCompletionAsync(layer.LayerId).ConfigureAwait(false)
                    : null,
                SupportsSpatialFilters = layer.Resource.ReadGeometryType() is not MetadataV2GeometryType.None,
                SupportsTemporalFilters = supportsTemporalFilters,
                TemporalFields = temporalFieldNames,
                Crs = $"EPSG:{srid.ToString(CultureInfo.InvariantCulture)}"
            });
        }

        var response = new FeatureStreamCapabilitiesResponse
        {
            Enabled = enabled,
            Edition = edition.ToString(),
            MinimumEdition = HonuaEdition.Pro.ToString(),
            Transports = enabled ? ["websocket", "sse"] : [],
            FilterFamilies = enabled
                ? ["layer", "bbox", "attribute", "temporal"]
                : [],
            ReplaySupported = enabled,
            CursorRetentionLimit = deps.RealtimeLimits.CursorRetentionLimit,
            HeartbeatIntervalSeconds = options.HeartbeatInterval.TotalSeconds,
            MaxConcurrentSessions = options.MaxConcurrentSessions,
            DeleteBeforeImages = enabled,
            Modes = enabled ? [DeltaModeValue, SnapshotModeValue, SnapshotThenDeltaModeValue] : [],
            SubscriptionSequence = enabled,
            MaxSnapshotFeatures = options.MaxSnapshotFeatures,
            MaxSnapshotScanRows = options.MaxSnapshotScanRows,
            MaxSnapshotBytes = options.MaxSnapshotBytes,
            // The mutable release version and the immutable deployment revision are separate
            // fields: evidence bound to a deployment must reference the revision.
            ServerVersion = deploymentIdentity.ReleaseVersion,
            DeploymentRevision = deploymentIdentity.Revision,
            DeploymentRevisionSource = deploymentIdentity.RevisionSource,
            // Published under both names on purpose: see FeatureStreamCapabilitiesResponse.ServerRevision.
            ServerRevision = deploymentIdentity.Revision,
            Conformance = conformance.DescribeCapability(),
            Layers = [.. layerCapabilities]
        };

        return Results.Json(
            ApiResponse<FeatureStreamCapabilitiesResponse>.CreateSuccess(response),
            FeatureStreamJsonContext.Default.ApiResponseFeatureStreamCapabilitiesResponse);

        async Task<bool?> ProbeBaselineCompletionAsync(int layerId)
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            if (StorageLayerFeatureReaders.IsSourceBacked(snapshot, layerId))
            {
                return false;
            }

            var cancellationToken = baselineBudget.Token;
            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            try
            {
                var featureCap = options.MaxSnapshotFeatures;
                var probeLimit = Math.Min(featureCap, BaselineGuidanceMaxProbeFeatures) + 1;
                var ids = await deps.FeatureReader.QueryObjectIdsAsync(layerId,
                    new FeatureQuery { Limit = probeLimit }, cancellationToken)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                // Visible ids beyond the cap prove truncation; fewer ids cannot prove the byte budget fits.
                return ids.Length > featureCap ? false : null;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && !context.RequestAborted.IsCancellationRequested)
            {
                FeatureStreamLog.BaselineGuidanceUnavailable(logger, layerId, exception);
                return null;
            }
        }
    }

    internal static IResult HandleListSessions(
        [FromServices] FeatureStreamSessionManager sessionManager,
        HttpContext context,
        ILogger<FeatureStreamEndpointsLog> logger)
    {
        if (Honua.Server.Features.Admin.PlatformDeployAuthority.Deny(context) is { } denied)
        {
            return denied;
        }

        var sessions = sessionManager.GetSessions();
        var now = DateTimeOffset.UtcNow;

        var sessionResponses = sessions.Select(s => new FeatureStreamSessionResponse
        {
            SessionId = s.SessionId,
            ConnectedAt = s.ConnectedAt,
            ClientLabel = s.ClientLabel,
            Transport = s.Transport,
            LastQueuedCursor = s.LastQueuedCursor,
            DurationSeconds = (now - s.ConnectedAt).TotalSeconds,
            HasFilter = s.HasFilter,
            FilterSummary = s.FilterSummary,
            ServiceIdFilter = s.ServiceIdFilter,
            LayerIdFilter = s.LayerIdFilter
        }).ToArray();

        var wsSessions = sessionResponses.Count(s => s.Transport == WebSocketTransport);
        var sseSessions = sessionResponses.Count(s => s.Transport == SseTransport);

        var response = new FeatureStreamStatusResponse
        {
            ActiveSessions = sessionResponses.Length,
            WebSocketSessions = wsSessions,
            SseSessions = sseSessions,
            SlowConsumerDrops = sessionManager.SlowConsumerDrops,
            HeartbeatsSent = sessionManager.HeartbeatsSent,
            Sessions = sessionResponses,
            GeneratedAt = now
        };

        return Results.Json(
            ApiResponse<FeatureStreamStatusResponse>.CreateSuccess(response),
            FeatureStreamJsonContext.Default.ApiResponseFeatureStreamStatusResponse);
    }

    internal static IResult HandleDisconnectSession(
        Guid sessionId,
        [FromServices] FeatureStreamSessionManager sessionManager,
        HttpContext context,
        ILogger<FeatureStreamEndpointsLog> logger)
    {
        if (Honua.Server.Features.Admin.PlatformDeployAuthority.Deny(context) is { } denied)
        {
            return denied;
        }

        if (!sessionManager.DisconnectSession(sessionId))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                string.Concat("Feature stream session ", sessionId.ToString(), " not found."));
        }

        return Results.Json(
            ApiResponse<object>.SuccessWithMessage(string.Concat("Session ", sessionId.ToString(), " disconnected.")),
            FeatureStreamJsonContext.Default.ApiResponseObject);
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static async Task WriteSseServiceRestartAsync(HttpContext context, FeatureStreamSession session)
    {
        if (!session.ServiceRestart || session.Lifecycle is not { } realtime || context.RequestAborted.IsCancellationRequested
            || !context.Response.HasStarted || context.Response.StatusCode != StatusCodes.Status200OK)
        {
            return;
        }

        try
        {
            await RealtimeStreamAdmission.WriteSseRetryAsync(context.Response, realtime, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client left or the drain deadline aborted the connection first.
        }
    }

    // Several limits can refuse a session (per client, per tenant or principal, per node), so the answer names none.
    private static IResult CreateSessionLimitExceeded(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Feature stream session limit reached; try again later.");
}

internal sealed class FeatureStreamEndpointsLog;
