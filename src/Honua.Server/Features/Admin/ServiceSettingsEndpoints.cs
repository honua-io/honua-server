// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Features.Admin;

internal static partial class ServiceSettingsEndpoints
{
    private const int DefaultMapServerMaxImageWidth = 4096;
    private const int DefaultMapServerMaxImageHeight = 4096;
    private const int DefaultMapServerImageWidth = 400;
    private const int DefaultMapServerImageHeight = 400;
    private const int DefaultMapServerDpi = 96;
    private const string DefaultMapServerFormat = "png";
    private const int DefaultMapServerMaxFeaturesPerLayer = 10_000;

    internal sealed class ServiceSettingsEndpointsLog;

    public static void MapServiceSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/services")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Services")
            .RequireAdminAuthorization();

        var list = AdminHttpOperationRouteBinding.ForApi("admin.services.list", "/services");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListServices)
            .WithAdminOperation(list.Definition).WithDisplayName("List Services");

        var settings = AdminHttpOperationRouteBinding.ForApi("admin.services.settings.get", "/services");
        group.MapMethods(settings.RoutePattern, settings.Methods, HandleGetSettings)
            .WithAdminOperation(settings.Definition).WithDisplayName("Get Service Settings");

        var protocols = AdminHttpOperationRouteBinding.ForApi("admin.services.protocols.set", "/services");
        group.MapMethods(protocols.RoutePattern, protocols.Methods, HandleUpdateProtocols)
            .WithAdminOperation(protocols.Definition)
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .WithDisplayName("Update Service Protocols");

        group.MapPut("/{serviceName}/mapserver", HandleUpdateMapServerSettings)
            .WithDisplayName("Update MapServer Settings")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Put }));

        var accessPolicy = AdminHttpOperationRouteBinding.ForApi("admin.services.access-policy.set", "/services");
        group.MapMethods(accessPolicy.RoutePattern, accessPolicy.Methods, HandleUpdateAccessPolicy)
            .WithAdminOperation(accessPolicy.Definition)
            .WithDisplayName("Update Access Policy")
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessPolicy);

        var timeInfo = AdminHttpOperationRouteBinding.ForApi("admin.services.timeinfo.set", "/services");
        group.MapMethods(timeInfo.RoutePattern, timeInfo.Methods, HandleUpdateTimeInfo)
            .WithAdminOperation(timeInfo.Definition).WithDisplayName("Update Time Info");

        MapServiceLayerMetadataEndpoints(group);
    }

    private static void MapServiceLayerMetadataEndpoints(IEndpointRouteBuilder group)
    {
        group.MapGet("/{serviceName}/layers/{serviceLayerIndex:int}/metadata", HandleGetLayerMetadata)
            .WithDisplayName("Get Layer Metadata")
            .Produces<ApiResponse<LayerMetadataResponse>>(200)
            .Produces<ApiResponse<object>>(404)
            .ProducesProblem(409);

        var layerMetadata = AdminHttpOperationRouteBinding.ForApi(
            "admin.services.layer-metadata.set", "/services", "/{serviceName}/layers/{serviceLayerIndex:int}/metadata");
        group.MapMethods(layerMetadata.RoutePattern, layerMetadata.Methods, HandleUpdateLayerMetadata)
            .WithAdminOperation(layerMetadata.Definition)
            .WithDisplayName("Update Layer Metadata")
            .Produces<ApiResponse<LayerMetadataResponse>>(200)
            .Produces<ApiResponse<object>>(400)
            .Produces<ApiResponse<object>>(404)
            .ProducesProblem(409)
            .ProducesProblem(422)
            .ProducesProblem(500)
            .ProducesProblem(501)
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerMetadata);
    }

    private static async Task<Results<Ok<ApiResponse<ServiceListPage>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleListServices(
            [FromServices] IMetadataV2GraphProvider graphProvider,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        if (!AdminListQueryParser.TryParse(context.Request.Query, out var listQuery, out var error))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(error));
        }

        try
        {
            listQuery = await ResolveLayerScopeOwnerAsync(listQuery, context).ConfigureAwait(false);

            var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
            if (ServiceCatalogPage.FolderIsMissing(snapshot, listQuery.FolderId, tenantId))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, detail: "Folder not found.");
            }

            var scope = new ServiceListScope
            {
                TenantId = tenantId,
                UnlistedProtocols = await ServableProtocolsAsync(context).ConfigureAwait(false)
            };
            context.Response.Headers.ETag = snapshot.Etag;
            return TypedResults.Ok(ApiResponse<ServiceListPage>.CreateSuccess(
                ServiceCatalogPage.Create(snapshot, listQuery, scope)));
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.ListServicesFailed(logger, ex);
            return TypedResults.Problem(
                title: "Service listing failed",
                detail: "An internal error occurred while listing services.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<AdminListQuery> ResolveLayerScopeOwnerAsync(AdminListQuery query, HttpContext context)
    {
        if (query.ConnectionId is null)
        {
            return query;
        }

        return query with
        {
            ManagedConnectionId = await Services.ManagedImportConnection.ResolveOwnerAsync(
                context.RequestServices, context.RequestAborted).ConfigureAwait(false)
        };
    }

    private static async Task<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetSettings(
            string serviceName,
            [FromServices] IMetadataV2GraphProvider graphProvider,
            [FromServices] IMetadataV2GraphStore? graphStore,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var snapshot = await GetSnapshotForServiceAsync(graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            if (!TryResolveServicesByName(snapshot, serviceName, out var services))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            var response = BuildSettingsResponse(serviceName, services);
            context.Response.Headers.ETag = snapshot.Etag;
            return TypedResults.Ok(ApiResponse<ServiceSettingsResponse>.CreateSuccess(response));
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.GetServiceSettingsFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), ex);
            return TypedResults.Problem(
                title: "Service settings retrieval failed",
                detail: "An internal error occurred while retrieving service settings.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateProtocols(
            string serviceName,
            UpdateProtocolsRequest request,
            [FromServices] IMetadataV2GraphProvider graphProvider,
            [FromServices] IMetadataV2GraphStore graphStore,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            if (request.EnabledProtocols is null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("Enabled protocols payload is required."));
            }

            var normalizedProtocols = request.EnabledProtocols
                .Where(static protocol => !string.IsNullOrWhiteSpace(protocol))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (normalizedProtocols.Length == 0)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure("At least one protocol must be enabled."));
            }

            // Validate protocol names
            var invalid = normalizedProtocols.Except(MetadataV2ServiceProtocols.All, StringComparer.Ordinal).ToArray();
            if (invalid.Length > 0)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(
                    $"Invalid protocol(s): {string.Join(", ", invalid)}. Valid values: {string.Join(", ", MetadataV2ServiceProtocols.All)}"));
            }

            var snapshot = await GetSnapshotForServiceAsync(graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            if (!TryResolveServicesByName(snapshot, serviceName, out _))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            await MutateServicesByNameAsync(
                new ServiceMutation(graphStore, serviceName,
                    svc => svc with { Protocols = normalizedProtocols }),
                context.RequestAborted).ConfigureAwait(false);
            await InvalidateServiceCatalogCacheAsync(context, graphProvider, serviceName, logger).ConfigureAwait(false);

            // Re-read to return updated state
            var refreshed = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            TryResolveServicesByName(refreshed, serviceName, out var updatedServices);
            var response = BuildSettingsResponse(serviceName, updatedServices ?? Array.Empty<MetadataV2Service>());
            return TypedResults.Ok(ApiResponse<ServiceSettingsResponse>.CreateSuccess(response));
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.UpdateProtocolsFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), ex);
            return TypedResults.Problem(
                title: "Protocol update failed",
                detail: "An internal error occurred while updating service protocols.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static Task<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateMapServerSettings(
            string serviceName,
            UpdateMapServerSettingsRequest request,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        // GAP: the legacy MapServer settings block (max image
        // width/height, default DPI, transparent flag, max features per layer) does not
        // have a typed V2 home for the full shape yet. Until a V2 MapServer extension
        // lands the endpoint refuses the operation honestly rather than silently
        // dropping the payload.
        _ = request;
        ServiceSettingsLog.UpdateMapServerSettingsFailed(
            logger,
            LogValueRedactor.SanitizeForLog(serviceName),
            new NotSupportedException(
                "MapServer settings have no Metadata v2 representation yet (#1035 cutover gap)."));
        return Task.FromResult<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>(
            TypedResults.Problem(
                title: "MapServer settings update not supported",
                detail:
                    "MapServer settings are not yet representable in the Metadata v2 graph. " +
                    "Track this gap on the metadata cutover epic before resuming the admin path.",
                statusCode: StatusCodes.Status501NotImplemented));
    }

    private static async Task<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateAccessPolicy(
            string serviceName,
            UpdateAccessPolicyRequest request,
            [FromServices] IMetadataV2GraphProvider graphProvider,
            [FromServices] IMetadataV2GraphStore graphStore,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var snapshot = await GetSnapshotForServiceAsync(graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            if (!TryResolveServicesByName(snapshot, serviceName, out _))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            await MutateServicesByNameAsync(
                new ServiceMutation(graphStore, serviceName, svc =>
                {
                    var existing = svc.AccessPolicy ?? new AccessPolicy();
                    return svc with
                    {
                        AccessPolicy = existing with
                        {
                            AllowAnonymous = request.AllowAnonymous ?? existing.AllowAnonymous,
                            AllowAnonymousWrite = request.AllowAnonymousWrite ?? existing.AllowAnonymousWrite,
                            AllowedRoles = request.AllowedRoles ?? existing.AllowedRoles,
                            AllowedWriteRoles = request.AllowedWriteRoles ?? existing.AllowedWriteRoles,
                        },
                    };
                }),
                context.RequestAborted, request.ExpectedMetadataEtag).ConfigureAwait(false);
            await InvalidateServiceCatalogCacheAsync(context, graphProvider, serviceName, logger).ConfigureAwait(false);

            var refreshed = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            TryResolveServicesByName(refreshed, serviceName, out var updatedServices);
            var response = BuildSettingsResponse(serviceName, updatedServices ?? Array.Empty<MetadataV2Service>());
            return TypedResults.Ok(ApiResponse<ServiceSettingsResponse>.CreateSuccess(response));
        }
        catch (MetadataV2GraphConcurrencyException)
        {
            return TypedResults.Problem(
                title: "Access policy metadata changed",
                detail: "Inspect service settings again before applying this access policy.",
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.UpdateAccessPolicyFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), ex);
            return TypedResults.Problem(
                title: "Access policy update failed",
                detail: "An internal error occurred while updating access policy.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static Task<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateTimeInfo(
            string serviceName,
            UpdateTimeInfoRequest request,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        // GAP: the v1 admin path exposed a service-scope time-info
        // editor that was actually applied to every layer on the service. In the V2
        // graph temporal metadata lives on MetadataV2Object.Temporal — there is no
        // service-level slot. Rather than silently fan-out across resources (which
        // would mask field-typed validation gaps) we refuse the operation and direct
        // callers to the per-layer endpoint until a service-level temporal extension
        // is designed.
        _ = request;
        ServiceSettingsLog.UpdateTimeInfoFailed(
            logger,
            LogValueRedactor.SanitizeForLog(serviceName),
            new NotSupportedException(
                "Service-level TimeInfo has no Metadata v2 representation. Use the per-layer endpoint."));
        return Task.FromResult<Results<Ok<ApiResponse<ServiceSettingsResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>(
            TypedResults.Problem(
                title: "Service-level TimeInfo update not supported",
                detail:
                    "Service-scope TimeInfo is not representable in the Metadata v2 graph. " +
                    "Use PUT /admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata instead.",
                statusCode: StatusCodes.Status501NotImplemented));
    }

    private static async Task<IResult>
        HandleUpdateLayerMetadata(
            string serviceName,
            int serviceLayerIndex,
            UpdateLayerMetadataRequest request,
            [FromServices] IMetadataV2GraphProvider graphProvider,
            [FromServices] IMetadataV2GraphStore graphStore,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var snapshot = await GetSnapshotForServiceAsync(graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            var target = ResolveFeatureLayerTarget(snapshot, serviceName, serviceLayerIndex);
            if (target.Error is not null)
                return target.Error;
            var resource = target.Resource!;

            // Raster mosaic settings have no Metadata v2 home. Refuse the whole
            // request so a 200 cannot echo a merge strategy that was not stored.
            if (request.RasterMosaic is not null)
            {
                ServiceSettingsLog.UpdateLayerMetadataFailed(
                    logger,
                    LogValueRedactor.SanitizeForLog(serviceName),
                    serviceLayerIndex,
                    new NotSupportedException("Raster mosaic settings have no Metadata v2 representation yet."));
                return TypedResults.Problem(
                    title: "Raster mosaic settings update not supported",
                    detail: "Raster mosaic settings have no Metadata v2 representation yet.",
                    statusCode: StatusCodes.Status501NotImplemented);
            }

            var governanceRequested = request.License is not null ||
                request.Attribution is not null ||
                request.Publisher is not null ||
                request.LicenseUrl is not null ||
                request.SourceUrl is not null;
            if (!LayerSourceGovernance.TryCreate(
                    request.License,
                    request.Attribution,
                    request.Publisher,
                    request.LicenseUrl,
                    request.SourceUrl,
                    out var sourceGovernance,
                    out var governanceError))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Invalid source governance: {governanceError}"));
            }

            if (RefuseInvalidExtrusion(request.Extrusion, resource) is { } extrusionRefusal)
            {
                return extrusionRefusal;
            }

            if (request.Display is { } previewDisplay
                && !AdminLayerAuthoringEndpoints.TryApplyDisplay(resource, previewDisplay, out _, out var displayError))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(displayError ?? "Invalid display settings."));
            }

            var extrusion = NormalizeExtrusionUnit(request.Extrusion);

            var connections = context.RequestServices.GetRequiredService<IAdoNetDatabaseConnectionProvider>();
            var mutation = await MutateResourceByIdAsync(
                graphStore,
                new LayerMetadataMutation(
                    connections,
                    new LayerMetadataTarget(serviceName, serviceLayerIndex, resource.Metadata.Id),
                    request.Editing),
                next =>
                {
                    if (request.Display is { } incomingDisplay)
                    {
                        if (!AdminLayerAuthoringEndpoints.TryApplyDisplay(next, incomingDisplay, out var displayUpdated, out var displayValidationError))
                        {
                            throw new ArgumentException(displayValidationError ?? "Invalid display settings.");
                        }

                        next = displayUpdated;
                    }

                    if (request.AccessPolicy is { } incomingAccessPolicy)
                    {
                        var existingAccessPolicy = next.AccessPolicy ?? new AccessPolicy();
                        next = next with
                        {
                            AccessPolicy = existingAccessPolicy with
                            {
                                AllowAnonymous = incomingAccessPolicy.AllowAnonymous ?? existingAccessPolicy.AllowAnonymous,
                                AllowAnonymousWrite = incomingAccessPolicy.AllowAnonymousWrite ?? existingAccessPolicy.AllowAnonymousWrite,
                                AllowedRoles = incomingAccessPolicy.AllowedRoles ?? existingAccessPolicy.AllowedRoles,
                                AllowedWriteRoles = incomingAccessPolicy.AllowedWriteRoles ?? existingAccessPolicy.AllowedWriteRoles
                            }
                        };
                    }

                    if (request.TimeInfo is { } incomingTimeInfo)
                    {
                        var existingTemporal = next.Temporal;
                        var startTimeField = incomingTimeInfo.StartTimeField is ""
                            ? null
                            : incomingTimeInfo.StartTimeField ?? existingTemporal?.StartTimeField;
                        var endTimeField = incomingTimeInfo.EndTimeField is ""
                            ? null
                            : incomingTimeInfo.EndTimeField ?? existingTemporal?.EndTimeField;
                        var trackIdField = incomingTimeInfo.TrackIdField is ""
                            ? null
                            : incomingTimeInfo.TrackIdField ?? existingTemporal?.TrackIdField;
                        next = next with
                        {
                            Temporal = ToV2Temporal(
                                startTimeField,
                                endTimeField,
                                trackIdField,
                                existing: existingTemporal)
                        };
                    }

                    next = next with
                    {
                        Extrusion = extrusion ?? next.Extrusion,
                        Metadata = governanceRequested
                            ? ApplySourceGovernancePatch(
                                next.Metadata,
                                request,
                                sourceGovernance,
                                DateTimeOffset.UtcNow)
                            : next.Metadata,
                    };
                    // RasterMosaic has no typed V2 home yet — silently drop until the V2
                    // raster extension lands. The v1 admin shape is preserved so
                    // GET responses can still echo what the caller PUT.
                    return next;
                },
                context.RequestAborted).ConfigureAwait(false);
            if (mutation.BindingConflict)
            {
                return TypedResults.Problem(
                    title: "FeatureServer layer changed during update",
                    detail: $"Layer {serviceLayerIndex} in service '{serviceName}' was relinked while its metadata was being updated.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            var persistedResource = mutation.Resource;
            if (persistedResource is null)
            {
                return TypedResults.NotFound(
                    ApiResponse<object>.Failure($"Layer {serviceLayerIndex} not found in service '{serviceName}'."));
            }

            await InvalidateServiceCatalogCacheAsync(context, graphProvider, serviceName, logger,
                request.Editing is not null || request.Display is not null ? persistedResource.Metadata.Id : null).ConfigureAwait(false);

            var persistedTarget = mutation.SavedSnapshot is not null
                ? ResolveFeatureLayerTarget(mutation.SavedSnapshot, serviceName, serviceLayerIndex)
                : target;
            var response = BuildLayerMetadataResponse(
                serviceLayerIndex,
                persistedResource,
                persistedTarget.Service ?? target.Service,
                persistedTarget.Publication ?? target.Publication);
            return TypedResults.Ok(ApiResponse<LayerMetadataResponse>.CreateSuccess(response));
        }
        catch (ArgumentException ex) when (request.Editing is not null || request.Display is not null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(ex.Message));
        }
        catch (MetadataV2GlobalIdIntegrityException ex)
        {
            return TypedResults.Problem(
                title: "Global-ID field conflicts with stored values",
                detail: ex.Message,
                statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.UpdateLayerMetadataFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), serviceLayerIndex, ex);
            return TypedResults.Problem(
                title: "Layer metadata update failed",
                detail: "An internal error occurred while updating layer metadata.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    // Graph validation failures name the offending field; the exception mapper answers them
    // with a 400 problem document instead of this handler's generic 500.
    private static bool IsUnexpectedFailure(Exception exception)
        => exception is not (OperationCanceledException or MetadataV2GraphValidationException);

    // A feature-only install cannot serve terrain or elevation, so the list does not advertise them
    // for services that leave their protocols unset. Service settings keep the full set, so a save
    // still stores "all". Without a raster store, or when the check fails, the list keeps the full set.
    internal static async Task<string[]> ServableProtocolsAsync(HttpContext context)
    {
        var rasterStorage = context.RequestServices.GetService<IRasterStorageAvailability>();
        if (rasterStorage is null)
        {
            return MetadataV2ServiceProtocols.All;
        }

        try
        {
            return await rasterStorage.IsInstalledAsync(context.RequestAborted).ConfigureAwait(false)
                ? MetadataV2ServiceProtocols.All
                : MetadataV2ServiceProtocols.WithoutRasterStorage;
        }
        catch (DbException)
        {
            return MetadataV2ServiceProtocols.All;
        }
    }

    private static async ValueTask<MetadataV2GraphSnapshot> GetSnapshotForServiceAsync(
        IMetadataV2GraphProvider graphProvider,
        IMetadataV2GraphStore? graphStore,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        // File-backed dev and test hosts register the provider only. A missing store must not
        // fail endpoint binding, and a provider hit does not need the persisted fallback.
        if (graphStore is null || TryResolveServicesByName(snapshot, serviceName, out _))
        {
            return snapshot;
        }

        return await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool TryResolveServicesByName(
        MetadataV2GraphSnapshot snapshot,
        string serviceName,
        out IReadOnlyList<MetadataV2Service> services)
    {
        var matches = snapshot.Graph.Services
            .Where(s => string.Equals(s.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        services = matches;
        return matches.Length > 0;
    }

    private static bool IsFeatureServerService(MetadataV2Graph graph, MetadataV2Service service)
        => service.ServiceType == MetadataV2ServiceType.EsriFeatureService ||
           service.Protocols.Contains(ServiceProtocols.FeatureServer, StringComparer.OrdinalIgnoreCase) ||
           graph.Publications.Any(publication =>
               string.Equals(publication.ServiceId, service.Metadata.Id, StringComparison.Ordinal) &&
               publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer);

    private static ServiceSettingsResponse BuildSettingsResponse(
        string serviceName,
        IReadOnlyList<MetadataV2Service> services)
    {
        // Union enabled protocols across every V2 service entry that shares this display
        // name. Service-level access policy collapses to the first matching service's
        // policy (deterministic per the graph's storage order). MapServer + TimeInfo
        // have no V2 home yet — see the matching gaps on the update handlers — so the
        // response carries default MapServer config and a null TimeInfo.
        var enabledProtocols = services
            .SelectMany(s => s.Protocols)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (enabledProtocols.Length == 0)
        {
            enabledProtocols = MetadataV2ServiceProtocols.All;
        }
        var accessPolicy = services.Select(s => s.AccessPolicy).FirstOrDefault(p => p is not null);

        return new ServiceSettingsResponse
        {
            ServiceName = serviceName,
            EnabledProtocols = enabledProtocols,
            AvailableProtocols = MetadataV2ServiceProtocols.All,
            AccessPolicy = accessPolicy is not null ? new AccessPolicyResponse
            {
                AllowAnonymous = accessPolicy.AllowAnonymous,
                AllowAnonymousWrite = accessPolicy.AllowAnonymousWrite,
                AllowedRoles = accessPolicy.AllowedRoles,
                AllowedWriteRoles = accessPolicy.AllowedWriteRoles
            } : null,
            // GAP: V2 has no service-scope TimeInfo; the v1 path
            // surfaced a service-level TimeInfo block here, and the matching update
            // handler now refuses the write. Mirror that here by always returning null.
            TimeInfo = null,
            MapServer = new MapServerSettingsResponse
            {
                MaxImageWidth = DefaultMapServerMaxImageWidth,
                MaxImageHeight = DefaultMapServerMaxImageHeight,
                DefaultImageWidth = DefaultMapServerImageWidth,
                DefaultImageHeight = DefaultMapServerImageHeight,
                DefaultDpi = DefaultMapServerDpi,
                DefaultFormat = DefaultMapServerFormat,
                DefaultTransparent = true,
                MaxFeaturesPerLayer = DefaultMapServerMaxFeaturesPerLayer
            }
        };
    }

    private static LayerMetadataResponse BuildLayerMetadataResponse(
        int serviceLayerIndex,
        MetadataV2Object resource,
        MetadataV2Service? service = null,
        MetadataV2Layer? publication = null)
    {
        var metadata = resource.Metadata;
        var accessPolicy = resource.AccessPolicy;
        var timeInfo = resource.Temporal;
        var display = resource.Display ?? new MetadataV2ObjectDisplay();
        var allowCreate = service is not null && publication is not null
            && MetadataV2EditCapabilities.Supports(service, publication, MetadataV2EditCapabilities.Create);
        var allowUpdate = service is not null && publication is not null
            && MetadataV2EditCapabilities.Supports(service, publication, MetadataV2EditCapabilities.Update);
        var allowDelete = service is not null && publication is not null
            && MetadataV2EditCapabilities.Supports(service, publication, MetadataV2EditCapabilities.Delete);
        var supportsAttachments = resource.Editing?.SupportsAttachments
            ?? ReadAttachmentAnnotation(resource, "honua.io/attachments")
            ?? ReadAttachmentAnnotation(resource, "supportsAttachments")
            ?? false;

        return new LayerMetadataResponse
        {
            ServiceLayerIndex = serviceLayerIndex,
            LayerName = metadata.Name,
            Editing = resource.Editing,
            EditingPolicy = new LayerMetadataEditingPolicyResponse
            {
                AllowCreate = allowCreate,
                AllowUpdate = allowUpdate,
                AllowDelete = allowDelete,
                SupportsAttachments = supportsAttachments,
                GlobalIdField = resource.Editing?.GlobalIdField,
                CanModify = resource.Editing?.CanModify ?? (allowCreate || allowUpdate || allowDelete)
            },
            Display = new LayerMetadataDisplayResponse
            {
                MinScale = display.MinScale,
                MaxScale = display.MaxScale,
                DefaultVisibility = display.DefaultVisibility,
                DisplayField = display.DisplayField,
                Queryable = display.Queryable,
                HasZ = display.HasZ,
                HasM = display.HasM
            },
            License = metadata.License,
            Attribution = metadata.Attribution,
            Publisher = metadata.Publisher,
            LicenseUrl = FindGovernanceLink(metadata, "license"),
            SourceUrl = FindGovernanceLink(metadata, "describedby"),
            AccessPolicy = accessPolicy is not null ? new AccessPolicyResponse
            {
                AllowAnonymous = accessPolicy.AllowAnonymous,
                AllowAnonymousWrite = accessPolicy.AllowAnonymousWrite,
                AllowedRoles = accessPolicy.AllowedRoles,
                AllowedWriteRoles = accessPolicy.AllowedWriteRoles
            } : null,
            TimeInfo = timeInfo is not null ? new TimeInfoResponse
            {
                StartTimeField = timeInfo.StartTimeField,
                EndTimeField = timeInfo.EndTimeField,
                TrackIdField = timeInfo.TrackIdField
            } : null,
            Extrusion = resource.Extrusion
        };
    }

    private static bool? ReadAttachmentAnnotation(MetadataV2Object resource, string key)
        => resource.Metadata.Annotations.TryGetValue(key, out var value) && bool.TryParse(value, out var parsed)
            ? parsed : null;

    // Validates an incoming extrusion block against the layer's fields, as the scene guide documents:
    // an invalid block is refused with 422 and the validator's stable codes, never silently dropped.
    private static ProblemHttpResult? RefuseInvalidExtrusion(MetadataV2ExtrusionInfo? extrusion, MetadataV2Object resource)
    {
        if (extrusion is null)
        {
            return null;
        }

        var errors = MetadataV2ExtrusionValidator.Validate(extrusion, resource.SchemaFields);
        return errors.Count == 0
            ? null
            : TypedResults.Problem(
                title: "Invalid extrusion",
                detail: $"The extrusion block is invalid: {string.Join(", ", errors)}.",
                statusCode: StatusCodes.Status422UnprocessableEntity,
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = errors[0]
                });
    }

    private static MetadataV2ExtrusionInfo? NormalizeExtrusionUnit(MetadataV2ExtrusionInfo? extrusion)
    {
        if (extrusion is null)
        {
            return null;
        }

        MetadataV2VerticalUnits.TryNormalize(extrusion.Unit, out var unit);
        return extrusion with
        {
            Unit = unit,
            AdditionalProperties = null
        };
    }

    private static MetadataV2ObjectMetadata ApplySourceGovernancePatch(
        MetadataV2ObjectMetadata current,
        UpdateLayerMetadataRequest request,
        LayerSourceGovernance? normalized,
        DateTimeOffset updatedAt)
    {
        var effectiveLicense = request.License is null ? current.License : normalized?.License;
        var currentLicenseUrl = FindGovernanceLink(current, "license");
        var requestedLicenseUrl = request.LicenseUrl;
        var normalizedLicenseUrl = normalized?.LicenseUrl;
        if (request.License is not null && request.LicenseUrl is null)
        {
            var previousDerivedLicenseUrl = LayerSourceGovernance.GetSpdxLicenseUrl(current.License);
            if (currentLicenseUrl is null ||
                string.Equals(currentLicenseUrl, previousDerivedLicenseUrl, StringComparison.Ordinal))
            {
                normalizedLicenseUrl = normalized?.EffectiveLicenseUrl;
                requestedLicenseUrl = normalizedLicenseUrl ?? string.Empty;
            }
        }

        var links = current.Links.ToList();
        PatchGovernanceLink(
            links,
            requestedLicenseUrl,
            normalizedLicenseUrl,
            "license",
            effectiveLicense,
            refreshTitle: request.License is not null);
        PatchGovernanceLink(
            links,
            request.SourceUrl,
            normalized?.SourceUrl,
            "describedby",
            "Source documentation");

        return current with
        {
            License = effectiveLicense,
            Attribution = request.Attribution is null ? current.Attribution : normalized?.Attribution,
            Publisher = request.Publisher is null ? current.Publisher : normalized?.Publisher,
            Links = links,
            UpdatedAt = current.UpdatedAt is { } currentUpdatedAt && currentUpdatedAt > updatedAt
                ? currentUpdatedAt
                : updatedAt
        };
    }

    private static void PatchGovernanceLink(
        List<MetadataV2Link> links,
        string? requestedValue,
        string? normalizedValue,
        string relation,
        string? title,
        bool refreshTitle = false)
    {
        var currentIndex = FindGovernanceLinkIndex(links, relation);
        var insertionIndex = links.FindIndex(link =>
            string.Equals(link.Rel, relation, StringComparison.OrdinalIgnoreCase));

        if (requestedValue is null)
        {
            if (refreshTitle && currentIndex >= 0)
            {
                links[currentIndex] = links[currentIndex] with { Title = title };
            }

            return;
        }

        var previous = currentIndex >= 0 ? links[currentIndex] : null;
        links.RemoveAll(link =>
            string.Equals(link.Rel, relation, StringComparison.OrdinalIgnoreCase));

        if (normalizedValue is not null)
        {
            var replacement = previous is null
                ? new MetadataV2Link
                {
                    Href = normalizedValue,
                    Rel = relation,
                    Title = title,
                    ManagedBy = LayerSourceGovernance.LinkManager
                }
                : previous with
                {
                    Href = normalizedValue,
                    Rel = relation,
                    Title = title,
                    ManagedBy = LayerSourceGovernance.LinkManager
                };
            if (insertionIndex >= 0)
            {
                links.Insert(Math.Min(insertionIndex, links.Count), replacement);
            }
            else
            {
                links.Add(replacement);
            }
        }
    }

    private static string? FindGovernanceLink(MetadataV2ObjectMetadata metadata, string relation)
    {
        var relationLinks = metadata.Links
            .Where(link => string.Equals(link.Rel, relation, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return relationLinks.FirstOrDefault(link =>
                   string.Equals(
                       link.ManagedBy,
                       LayerSourceGovernance.LinkManager,
                       StringComparison.Ordinal))?.Href ??
               relationLinks.FirstOrDefault()?.Href;
    }

    private static int FindGovernanceLinkIndex(List<MetadataV2Link> links, string relation)
    {
        var relationIndex = -1;
        for (var i = 0; i < links.Count; i++)
        {
            if (!string.Equals(links[i].Rel, relation, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            relationIndex = relationIndex < 0 ? i : relationIndex;
            if (string.Equals(
                    links[i].ManagedBy,
                    LayerSourceGovernance.LinkManager,
                    StringComparison.Ordinal))
            {
                return i;
            }
        }

        return relationIndex;
    }

    private static async Task InvalidateServiceCatalogCacheAsync(
        HttpContext context,
        IMetadataV2GraphProvider graphProvider,
        string serviceName,
        ILogger<ServiceSettingsEndpointsLog> logger,
        string? resourceId = null)
    {
        var cacheInvalidator = context.RequestServices.GetService<OutputCacheInvalidationService>();
        if (cacheInvalidator == null)
        {
            return;
        }

        try
        {
            // V2 cutover: resolve the service's layer ids from the canonical graph.
            // Reading LayerIndex also honors snapshots that predate Identifier and
            // still carry only the legacy top-level layerIndex value.
            var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            var serviceIds = snapshot.Graph.Services
                .Where(s => string.Equals(s.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Metadata.Id)
                .ToHashSet(StringComparer.Ordinal);
            var layerIds = snapshot.Graph.Publications
                .Where(p => serviceIds.Contains(p.ServiceId) || (resourceId is not null && p.ResourceId == resourceId))
                .Select(p => p.LayerIndex)
                .Where(layerIndex => layerIndex.HasValue)
                .Select(layerIndex => layerIndex!.Value)
                .Distinct()
                .ToArray();

            await cacheInvalidator.InvalidateServiceCatalogAsync(
                resourceId is null ? serviceName : null,
                layerIds,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.InvalidateServiceCatalogCacheFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), ex);
        }
    }

    private static async Task<(MetadataV2Object? Resource, MetadataV2GraphSnapshot? SavedSnapshot, bool BindingConflict)> MutateResourceByIdAsync(
        IMetadataV2GraphStore graphStore,
        LayerMetadataMutation mutation,
        Func<MetadataV2Object, MetadataV2Object> mutate,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var bindingState = ResolveFeatureLayerBindingState(
                snapshot.Graph,
                mutation.Target.ServiceName,
                mutation.Target.ServiceLayerIndex,
                mutation.Target.ResourceId);
            if (bindingState == FeatureLayerBindingState.Conflict)
            {
                return (null, null, true);
            }
            if (bindingState == FeatureLayerBindingState.NotFound)
            {
                return (null, null, false);
            }

            var resources = snapshot.Graph.Resources.ToArray();
            var resourceIndex = Array.FindIndex(resources, resource =>
                string.Equals(resource.Metadata.Id, mutation.Target.ResourceId, StringComparison.Ordinal));
            if (resourceIndex < 0)
            {
                return (null, null, false);
            }

            var mutatedResource = mutate(resources[resourceIndex]);
            resources[resourceIndex] = mutatedResource;

            var updated = snapshot.Graph with
            {
                Resources = resources,
                Revision = snapshot.Graph.Revision + 1,
            };

            if (mutation.EditingPatch is not null)
            {
                (updated, mutatedResource) = await ApplyEditingPatchAsync(
                    mutation, new EditingGraphUpdate(snapshot, updated), cancellationToken).ConfigureAwait(false);
            }

            try
            {
                var saved = await graphStore.SaveAsync(updated, snapshot.Etag, cancellationToken).ConfigureAwait(false);
                return (mutatedResource, saved, false);
            }
            catch (Exception ex) when (IsEtagMismatch(ex) && attempt < MetadataMutationMaxAttempts)
            {
                // Concurrent etag bump — re-read and re-apply against the fresh snapshot.
            }
        }
    }

    private static FeatureLayerBindingState ResolveFeatureLayerBindingState(
        MetadataV2Graph graph,
        string serviceName,
        int serviceLayerIndex,
        string expectedResourceId)
    {
        var matchingServices = graph.Services
            .Where(service => string.Equals(
                service.Metadata.Name,
                serviceName,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matchingServices.Length == 0)
        {
            return FeatureLayerBindingState.NotFound;
        }

        var featureServiceIds = FindFeatureServiceIds(graph, matchingServices);
        if (featureServiceIds.Count == 0)
        {
            return FeatureLayerBindingState.Conflict;
        }

        var snapshot = new MetadataV2GraphSnapshot(graph, "\"feature-layer-binding\"", DateTimeOffset.UtcNow);
        var currentResourceIds = FindLayerMetadataResourceIds(snapshot, featureServiceIds, serviceLayerIndex);
        if (currentResourceIds.Length == 0)
        {
            return FeatureLayerBindingState.NotFound;
        }
        if (currentResourceIds.Length != 1 ||
            !string.Equals(currentResourceIds[0], expectedResourceId, StringComparison.Ordinal))
        {
            return FeatureLayerBindingState.Conflict;
        }

        return FeatureLayerBindingState.Bound;
    }

    private enum FeatureLayerBindingState
    {
        Bound,
        NotFound,
        Conflict,
    }

    // Creates the V2 MetadataV2ObjectTemporal block. Treats an entirely-empty time info as
    // "clear temporal" — returns null so the resource turns non-temporal — to preserve
    // clear-on-empty-PUT semantics. Preserves an existing declared extent when
    // only the field names are changing.
    private static MetadataV2ObjectTemporal? ToV2Temporal(
        string? startTimeField,
        string? endTimeField,
        string? trackIdField,
        MetadataV2ObjectTemporal? existing)
    {
        if (string.IsNullOrEmpty(startTimeField)
            && string.IsNullOrEmpty(endTimeField)
            && string.IsNullOrEmpty(trackIdField))
        {
            return null;
        }

        return new MetadataV2ObjectTemporal
        {
            StartTimeField = startTimeField,
            EndTimeField = endTimeField,
            TrackIdField = trackIdField,
            Extent = existing?.Extent,
        };
    }
}
