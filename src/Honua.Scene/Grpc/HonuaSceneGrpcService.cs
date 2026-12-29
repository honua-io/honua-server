// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

[BindServiceMethod(typeof(HonuaSceneServiceBinding), nameof(HonuaSceneServiceBinding.BindService))]
internal sealed partial class HonuaSceneGrpcService : Proto.SceneService.SceneServiceBase
{
    private const int MaxPageSize = 1000;

    private readonly ISceneDatasetRegistry _registry;
    private readonly SceneDatasetOptions _options;
    private readonly ILogger<HonuaSceneGrpcService> _logger;

    public HonuaSceneGrpcService(
        ISceneDatasetRegistry registry,
        IOptions<SceneDatasetOptions> options,
        ILogger<HonuaSceneGrpcService> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _registry = registry;
        _options = options.Value;
        _logger = logger;
    }

    public override async Task<Proto.ListScenesResponse> ListScenes(
        Proto.ListScenesRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        using var activity = HonuaTelemetry.StartActivity(SceneGrpcTelemetry.ListScenesActivity);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Grpc);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, SceneGrpcTelemetry.ListScenesOperation);

        var registration = ResolveRegistrationService(context);
        var baseUrl = ResolveSafeHttpBaseUrl(context);

        var catalog = await SceneCatalog
            .ListActiveAsync(registration, _registry, _options, context.CancellationToken)
            .ConfigureAwait(false);
        var readable = SceneAccessGuard.FilterReadable(context, catalog);

        var scenes = new List<Proto.SceneMetadata>(readable.Count);
        foreach (var resolved in readable)
        {
            scenes.Add(resolved.Record is not null
                ? SceneGrpcMapping.ToSceneMetadata(resolved.Record, baseUrl)
                : SceneGrpcMapping.ToSceneMetadata(resolved.Scene!, baseUrl));
        }

        // Apply the proto's optional spatial constraint: when an extent filter is
        // supplied, include only scenes whose advertised extent intersects it.
        // Scenes that carry no extent are included (their footprint is unknown, so
        // they cannot be excluded). Mirrors SceneTileCatalog.IntersectsExtent.
        // SceneCatalog already orders by id (Ordinal), so preserve that order.
        var filter = request.Extent?.Extent;
        var ordered = filter is null
            ? scenes
            : scenes.Where(scene => SceneIntersectsExtent(scene, filter)).ToList();

        // Geospatial.Grpc 0.2.0-alpha.1 retired result_offset / result_record_count on
        // ListScenesRequest in favour of page_size plus an opaque page_token, and replaced
        // ListScenesResponse.exceeded_transfer_limit with next_page_token. The catalog is a
        // stably ordered in-memory merge, so the token is an encoded offset (SceneCatalogPageToken).
        if (!SceneCatalogPageToken.TryDecode(request.PageToken, out var offset))
        {
            Log.InvalidArgument(_logger, SceneGrpcTelemetry.ListScenesOperation, "page_token is not a valid continuation token.");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "page_token is not a valid continuation token."));
        }

        var count = request.PageSize > 0 ? Math.Min(request.PageSize, MaxPageSize) : 0;

        // Intentional protocol divergence (documented per AGENTS.md "If a protocol
        // intentionally diverges ... document why in code and add direct
        // endpoint-level tests"): the proto comments page_size's zero as
        // "server default", but the scene catalog is a small, bounded set of
        // published scenes (not an unbounded feature table), so a zero/unset size
        // returns the entire catalog rather than imposing an arbitrary default page
        // size. This keeps a typical "list all my scenes" call complete in one round
        // trip. Covered by ListScenes_ZeroPageSize_ReturnsEntireCatalog.
        IEnumerable<Proto.SceneMetadata> page = ordered.Skip(offset);
        if (count > 0)
        {
            page = page.Take(count);
        }

        var response = new Proto.ListScenesResponse();
        response.Scenes.AddRange(page);

        // Only a bounded page can have a successor: an unbounded (page_size <= 0) call
        // already returned the whole remaining catalog. Use 64-bit arithmetic so large
        // page_token offsets cannot overflow int32.
        if (count > 0 && (long)offset + count < ordered.Count)
        {
            response.NextPageToken = SceneCatalogPageToken.Encode(offset + count);
        }

        activity?.SetTag(SceneGrpcTelemetry.SceneCountTag, response.Scenes.Count);
        return response;
    }

    public override async Task<Proto.GetSceneResponse> GetScene(
        Proto.GetSceneRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(request.SceneId))
        {
            Log.InvalidArgument(_logger, SceneGrpcTelemetry.GetSceneOperation, "scene_id is required.");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "scene_id is required."));
        }

        using var activity = HonuaTelemetry.StartActivity(SceneGrpcTelemetry.GetSceneActivity);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Grpc);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, SceneGrpcTelemetry.GetSceneOperation);
        activity?.SetTag(SceneGrpcTelemetry.SceneIdTag, request.SceneId);

        var authorized = await AuthorizeSceneAsync(request.SceneId, SceneGrpcTelemetry.GetSceneOperation, context)
            .ConfigureAwait(false);
        var baseUrl = ResolveSafeHttpBaseUrl(context);

        var metadata = authorized.Scene.Record is not null
            ? SceneGrpcMapping.ToSceneMetadata(authorized.Scene.Record, baseUrl)
            : SceneGrpcMapping.ToSceneMetadata(authorized.Scene.Scene!, baseUrl);

        return new Proto.GetSceneResponse { Scene = metadata };
    }

    public override async Task<Proto.ResolveSceneResponse> ResolveScene(
        Proto.ResolveSceneRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(request.SceneId))
        {
            Log.InvalidArgument(_logger, SceneGrpcTelemetry.ResolveSceneOperation, "scene_id is required.");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "scene_id is required."));
        }

        using var activity = HonuaTelemetry.StartActivity(SceneGrpcTelemetry.ResolveSceneActivity);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Grpc);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, SceneGrpcTelemetry.ResolveSceneOperation);
        activity?.SetTag(SceneGrpcTelemetry.SceneIdTag, request.SceneId);

        var authorized = await AuthorizeSceneAsync(request.SceneId, SceneGrpcTelemetry.ResolveSceneOperation, context)
            .ConfigureAwait(false);
        var configuration = ResolveConfiguration(context);
        var baseUrl = ResolveSafeHttpBaseUrl(context);
        var grpcTargets = authorized.ThreeDTilesDeliveryPermitted
            ? SceneGrpcTargetResolver.ResolveTargets(configuration)
            : [];
        var response = SceneGrpcResolutionMapper.ToResolveSceneResponse(new SceneResolveProjectionInput
        {
            Entry = authorized.Entry,
            Resolution = SceneCatalog.ResolveEndpoints(authorized.Entry, baseUrl ?? string.Empty),
            SafeHttpBaseUrl = baseUrl,
            GrpcTargets = grpcTargets,
            EditionEntitled = authorized.EditionEntitled,
            HttpSceneServingPermitted = authorized.HttpSceneServingPermitted,
            ThreeDTilesDeliveryPermitted = authorized.ThreeDTilesDeliveryPermitted,
            AllowAccessSessionAffordance = SceneGrpcTargetResolver.HasExplicitPublicBaseUrl(configuration),
        });

        activity?.SetTag(SceneGrpcTelemetry.EndpointCountTag, response.Endpoints.Count);
        return response;
    }

    private async Task<AuthorizedScene> AuthorizeSceneAsync(
        string sceneId,
        string operation,
        ServerCallContext context)
    {
        try
        {
            return await SceneCanonicalPolicy
                .AuthorizeReadAsync(sceneId, new ScenePolicyContext(context, _registry, ResolveConfiguration(context)))
                .ConfigureAwait(false);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            Log.SceneNotFound(_logger, operation, sceneId);
            throw;
        }
    }

    private static IConfiguration? ResolveConfiguration(ServerCallContext context)
        => context.GetHttpContext()?.RequestServices.GetService<IConfiguration>();

    private static string? ResolveSafeHttpBaseUrl(ServerCallContext context)
        => SceneGrpcTargetResolver.ResolveSafeHttpBaseUrl(
            context.GetHttpContext(),
            ResolveConfiguration(context));

    private static bool SceneIntersectsExtent(Proto.SceneMetadata scene, Proto.Extent filter)
    {
        var sceneExtent = scene.Extent?.Extent;
        if (sceneExtent is null)
        {
            return true;
        }

        return SceneTileCatalog.EnvelopesIntersect(
            sceneExtent.Xmin, sceneExtent.Ymin, sceneExtent.Xmax, sceneExtent.Ymax,
            filter.Xmin, filter.Ymin, filter.Xmax, filter.Ymax);
    }

    private static ISceneRegistrationService? ResolveRegistrationService(ServerCallContext context)
        => context.GetHttpContext()?.RequestServices.GetService<ISceneRegistrationService>();

    private static partial class Log
    {
        [LoggerMessage(EventId = 8443, Level = LogLevel.Debug,
            Message = "gRPC scene {Operation} rejected: {Reason}")]
        public static partial void InvalidArgument(ILogger logger, string operation, string reason);

        [LoggerMessage(EventId = 8444, Level = LogLevel.Debug,
            Message = "gRPC scene {Operation} did not find scene {SceneId}.")]
        public static partial void SceneNotFound(ILogger logger, string operation, string sceneId);
    }
}
