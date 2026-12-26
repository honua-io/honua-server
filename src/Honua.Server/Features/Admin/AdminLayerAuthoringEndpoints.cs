// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerAuthoringEndpoints
{
    private const string PopupInfoExtensionKey = "geoservices:popupInfo";
    private const string DrawingInfoExtensionKey = "geoservices:drawingInfo";
    private const int MaxRelationships = 64;
    internal const int MaxSymbologyRules = 256;
    internal const int MaxSymbologyRuleTextLength = 256;
    private const int MetadataMutationMaxAttempts = 5;

    public static void MapAdminLayerAuthoringEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/metadata/layers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata", "Authoring")
            .RequireAdminAuthorization();

        var getDisplay = AdminHttpOperationRouteBinding.ForApi("admin.layer.display.get", "/metadata/layers", "/{storageLayerId:int}/display");
        _ = group.MapMethods(getDisplay.RoutePattern, getDisplay.Methods, HandleGetDisplay).WithAdminOperation(getDisplay.Definition);
        var setDisplay = AdminHttpOperationRouteBinding.ForApi("admin.layer.display.set", "/metadata/layers", "/{storageLayerId:int}/display");
        _ = group.MapMethods(setDisplay.RoutePattern, setDisplay.Methods, HandleSetDisplay).WithAdminOperation(setDisplay.Definition);
        var getSpatial = AdminHttpOperationRouteBinding.ForApi("admin.layer.spatial.get", "/metadata/layers", "/{storageLayerId:int}/spatial");
        _ = group.MapMethods(getSpatial.RoutePattern, getSpatial.Methods, HandleGetSpatial).WithAdminOperation(getSpatial.Definition);
        var setSpatial = AdminHttpOperationRouteBinding.ForApi("admin.layer.spatial.set", "/metadata/layers", "/{storageLayerId:int}/spatial");
        _ = group.MapMethods(setSpatial.RoutePattern, setSpatial.Methods, HandleSetSpatial).WithAdminOperation(setSpatial.Definition);
        var getExtrusion = AdminHttpOperationRouteBinding.ForApi("admin.layer.extrusion.get", "/metadata/layers", "/{storageLayerId:int}/extrusion");
        _ = group.MapMethods(getExtrusion.RoutePattern, getExtrusion.Methods, HandleGetExtrusion).WithAdminOperation(getExtrusion.Definition);
        var setExtrusion = AdminHttpOperationRouteBinding.ForApi("admin.layer.extrusion.set", "/metadata/layers", "/{storageLayerId:int}/extrusion");
        _ = group.MapMethods(setExtrusion.RoutePattern, setExtrusion.Methods, HandleSetExtrusion).WithAdminOperation(setExtrusion.Definition);
        var getStatus = AdminHttpOperationRouteBinding.ForApi("admin.layer.status.get", "/metadata/layers", "/{storageLayerId:int}/status");
        _ = group.MapMethods(getStatus.RoutePattern, getStatus.Methods, HandleGetStatus).WithAdminOperation(getStatus.Definition);
        var setStatus = AdminHttpOperationRouteBinding.ForApi("admin.layer.status.set", "/metadata/layers", "/{storageLayerId:int}/status");
        _ = group.MapMethods(setStatus.RoutePattern, setStatus.Methods, HandleSetStatus).WithAdminOperation(setStatus.Definition)
            .AddAgentApprovalFilter(AgentApprovalFilter.LayerState);
        var getPopup = AdminHttpOperationRouteBinding.ForApi("admin.layer.popup-info.get", "/metadata/layers", "/{storageLayerId:int}/popup-info");
        _ = group.MapMethods(getPopup.RoutePattern, getPopup.Methods, HandleGetPopupInfo).WithAdminOperation(getPopup.Definition);
        var setPopup = AdminHttpOperationRouteBinding.ForApi("admin.layer.popup-info.set", "/metadata/layers", "/{storageLayerId:int}/popup-info");
        _ = group.MapMethods(setPopup.RoutePattern, setPopup.Methods, HandleSetPopupInfo).WithAdminOperation(setPopup.Definition);
        var getDrawing = AdminHttpOperationRouteBinding.ForApi("admin.layer.drawing-info.get", "/metadata/layers", "/{storageLayerId:int}/drawing-info");
        _ = group.MapMethods(getDrawing.RoutePattern, getDrawing.Methods, HandleGetDrawingInfo).WithAdminOperation(getDrawing.Definition);
        var setDrawing = AdminHttpOperationRouteBinding.ForApi("admin.layer.drawing-info.set", "/metadata/layers", "/{storageLayerId:int}/drawing-info");
        _ = group.MapMethods(setDrawing.RoutePattern, setDrawing.Methods, HandleSetDrawingInfo).WithAdminOperation(setDrawing.Definition);
        _ = group.MapGet("/{storageLayerId:int}/relationships", HandleGetRelationships).WithName("GetAdminLayerRelationships");
        _ = group.MapPut("/{storageLayerId:int}/relationships", HandleSetRelationships)
            .WithName("SetAdminLayerRelationships")
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        _ = group.MapPut("/relationships/batch", HandleSetRelationshipsBatch)
            .WithName("SetAdminLayerRelationshipsBatch")
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        _ = group.MapGet("/{storageLayerId:int}/foreign-keys", HandleGetForeignKeys).WithName("GetAdminLayerForeignKeys");
    }

    // ---- popupInfo + drawingInfo (resource.Extensions documents) ----------------------------------------

    private static Task<IResult> HandleGetPopupInfo(
        int storageLayerId, HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IMetadataV2GraphStore graphStore,
        CancellationToken cancellationToken) =>
        GetExtensionAsync(storageLayerId, PopupInfoExtensionKey, context, resourceValidator, graphStore, cancellationToken);

    private static Task<IResult> HandleSetPopupInfo(
        int storageLayerId, JsonElement document, HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken) =>
        SetExtensionAsync(storageLayerId, PopupInfoExtensionKey, document, context, resourceValidator, graphStore, cacheInvalidator, cancellationToken);

    private static Task<IResult> HandleGetDrawingInfo(
        int storageLayerId, HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IMetadataV2GraphStore graphStore,
        CancellationToken cancellationToken) =>
        GetExtensionAsync(storageLayerId, DrawingInfoExtensionKey, context, resourceValidator, graphStore, cancellationToken);

    private static Task<IResult> HandleSetDrawingInfo(
        int storageLayerId, JsonElement document, HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken) =>
        SetExtensionAsync(storageLayerId, DrawingInfoExtensionKey, document, context, resourceValidator, graphStore, cacheInvalidator, cancellationToken);

    private static async Task<IResult> GetExtensionAsync(
        int storageLayerId, string key, HttpContext context,
        IResourceValidator resourceValidator, IMetadataV2GraphStore graphStore, CancellationToken cancellationToken)
    {
        var (resource, problem) = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, cancellationToken).ConfigureAwait(false);
        if (problem != null || resource == null)
        {
            return problem!;
        }

        JsonElement? document = resource.Extensions is not null
            && resource.Extensions.TryGetValue(key, out var stored)
            && stored.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? stored
                : null;

        return Results.Json(
            ApiResponse<LayerAuthoringDocumentResponse>.CreateSuccess(new LayerAuthoringDocumentResponse
            {
                StorageLayerId = storageLayerId,
                Document = document,
            }),
            LayerAuthoringJsonContext.Default.ApiResponseLayerAuthoringDocumentResponse);
    }

    private static async Task<IResult> SetExtensionAsync(
        int storageLayerId, string key, JsonElement document, HttpContext context,
        IResourceValidator resourceValidator, IMetadataV2GraphStore graphStore,
        OutputCacheInvalidationService cacheInvalidator, CancellationToken cancellationToken)
    {
        var (resource, problem) = await ServiceResourceValidationHelpers.ValidateAdminStorageLayerAsync((storageLayerId, context), resourceValidator, cancellationToken).ConfigureAwait(false);
        if (problem != null || resource == null)
        {
            return problem!;
        }

        var preview = AdminLayerConfigurationTargets.Resolve(
            await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false),
            storageLayerId);
        if (preview.IsAmbiguous)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                preview.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        // An empty/null body clears the document; otherwise it must be a JSON object.
        var clearing = document.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
        if (!clearing && document.ValueKind != JsonValueKind.Object)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context, StatusCodes.Status400BadRequest, "The document must be a JSON object (or null to clear).");
        }

        var stored = clearing ? (JsonElement?)null : document.Clone();
        var written = await AdminLayerConfigurationTargets.WriteAsync(
            graphStore, storageLayerId, res => WithExtension(res, key, stored), cancellationToken).ConfigureAwait(false);
        if (written.IsAmbiguous)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status409Conflict,
                written.ConflictDetail ?? "The layer id is published by more than one resource.");
        }

        await cacheInvalidator.InvalidateServiceCatalogAsync(null, [storageLayerId], cancellationToken).ConfigureAwait(false);

        return Results.Json(
            ApiResponse<LayerAuthoringDocumentResponse>.CreateSuccess(new LayerAuthoringDocumentResponse
            {
                StorageLayerId = storageLayerId,
                Document = stored,
            }),
            LayerAuthoringJsonContext.Default.ApiResponseLayerAuthoringDocumentResponse);
    }

    private static MetadataV2Object WithExtension(MetadataV2Object resource, string key, JsonElement? value)
    {
        var extensions = resource.Extensions.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (value is { } element)
        {
            extensions[key] = element;
        }
        else
        {
            extensions.Remove(key);
        }

        return resource with { Extensions = extensions };
    }

    // ---- relationships (resource.Relationships) ---------------------------------------------------------

    private static async Task<IResult> HandleGetRelationships(
        int storageLayerId, HttpContext context,
        [FromServices] IMetadataV2GraphStore graphStore,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var (resource, error) = ResolveRelationshipResource(storageLayerId, snapshot, context);
        if (error is not null || resource is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound,
                error ?? $"Layer {storageLayerId} was not found.");
        }

        context.Response.Headers.ETag = snapshot.Etag;
        return Results.Json(
            ApiResponse<LayerRelationshipResponse>.CreateSuccess(BuildRelationshipResponse(storageLayerId, resource, snapshot)),
            LayerAuthoringJsonContext.Default.ApiResponseLayerRelationshipResponse);
    }

    private static async Task<IResult> HandleSetRelationships(
        int storageLayerId, LayerRelationshipUpdateRequest request, HttpContext context,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken)
    {
        var batch = new LayerRelationshipBatchUpdateRequest
        {
            Layers = [new LayerRelationshipBatchUpdateItem { StorageLayerId = storageLayerId, Relationships = request.Relationships }],
        };
        var (saved, problem) = await ApplyRelationshipBatchAsync(
            batch, context, graphStore, cacheInvalidator, cancellationToken).ConfigureAwait(false);
        if (problem is not null || saved is null)
        {
            return problem!;
        }

        context.Response.Headers.ETag = saved.Etag;
        var resource = ResolveRelationshipResource(storageLayerId, saved, context).Resource!;
        return Results.Json(
            ApiResponse<LayerRelationshipResponse>.CreateSuccess(BuildRelationshipResponse(storageLayerId, resource, saved)),
            LayerAuthoringJsonContext.Default.ApiResponseLayerRelationshipResponse);
    }

    private static (MetadataV2Relationship[] Relationships, string? Error) BuildRelationships(
        int storageLayerId, MetadataV2Object resource, LayerRelationshipUpdateRequest request, MetadataV2GraphSnapshot snapshot, HttpContext context)
    {
        if (request.Relationships is null || request.Relationships.Count > MaxRelationships)
        {
            return ([], $"At most {MaxRelationships} relationships are allowed.");
        }

        var originFields = resource.SchemaFields.Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<MetadataV2Relationship>(request.Relationships.Count);

        foreach (var item in request.Relationships)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Name))
            {
                return ([], "Each relationship requires an id and a name.");
            }

            if (!seenIds.Add(item.Id))
            {
                return ([], $"Relationship '{item.Id}' is configured more than once.");
            }

            if (string.IsNullOrWhiteSpace(item.OriginField) || !originFields.Contains(item.OriginField))
            {
                return ([], $"Origin field '{item.OriginField}' does not exist on layer {storageLayerId}.");
            }

            if (!IsValidCardinality(item.Cardinality))
            {
                return ([], $"Relationship '{item.Id}' cardinality must be one-to-one, one-to-many, or many-to-many.");
            }

            var role = string.IsNullOrWhiteSpace(item.Role) ? "origin" : item.Role;
            if (!string.Equals(role, "origin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(role, "destination", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(role, "esriRelRoleOrigin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(role, "esriRelRoleDestination", StringComparison.OrdinalIgnoreCase))
            {
                return ([], $"Relationship '{item.Id}' role must be origin or destination.");
            }

            if (item.RelatedStorageLayerIdError is { } idError)
            {
                return ([], $"Relationship '{item.Id}': {idError}");
            }

            var (targetResource, targetError) = ResolveRelationshipResource(item.RelatedStorageLayerId, snapshot, context);
            if (targetError is not null || targetResource is null)
            {
                return ([], targetError);
            }

            if (!targetResource.SchemaFields.Any(field => field.Name.Equals(item.DestinationField, StringComparison.OrdinalIgnoreCase)))
            {
                return ([], $"Destination field '{item.DestinationField}' does not exist on related layer {item.RelatedStorageLayerId}.");
            }

            result.Add(new MetadataV2Relationship
            {
                Id = item.Id,
                Name = item.Name,
                Description = item.Description,
                RelatedResourceId = targetResource.Metadata.Id,
                Role = role,
                Cardinality = item.Cardinality,
                OriginField = item.OriginField,
                DestinationField = item.DestinationField,
                GeoServicesRelationshipId = item.GeoServicesRelationshipId,
                Composite = item.Composite,
            });
        }

        return (result.ToArray(), null);
    }

    private static LayerRelationshipResponse BuildRelationshipResponse(
        int storageLayerId, MetadataV2Object resource, MetadataV2GraphSnapshot snapshot)
    {
        var items = resource.Relationships.Select(rel => new LayerRelationshipItem
        {
            Id = rel.Id,
            Name = rel.Name,
            Description = rel.Description,
            RelatedStorageLayerId = ResolveStorageLayerIdForResource(rel.RelatedResourceId, snapshot),
            Role = rel.Role,
            Cardinality = rel.Cardinality,
            OriginField = rel.OriginField,
            DestinationField = rel.DestinationField,
            GeoServicesRelationshipId = rel.GeoServicesRelationshipId,
            Composite = rel.Composite,
        }).ToArray();

        return new LayerRelationshipResponse { StorageLayerId = storageLayerId, Relationships = items };
    }

    private static int ResolveStorageLayerIdForResource(string resourceId, MetadataV2GraphSnapshot snapshot)
    {
        return snapshot.Index.ResourcesById.TryGetValue(resourceId, out var resource)
            ? snapshot.ResolveStorageLayerId(resource) ?? -1
            : -1;
    }

    private static bool IsValidCardinality(string cardinality) =>
        string.Equals(cardinality, "one-to-one", StringComparison.OrdinalIgnoreCase)
        || string.Equals(cardinality, "one-to-many", StringComparison.OrdinalIgnoreCase)
        || string.Equals(cardinality, "many-to-many", StringComparison.OrdinalIgnoreCase);

    // ---- shared helpers ---------------------------------------------------------------------------------

    private static bool IsEtagMismatch(Exception exception) =>
        exception is InvalidOperationException
        && exception.Message.Contains("etag mismatch", StringComparison.OrdinalIgnoreCase);
}
