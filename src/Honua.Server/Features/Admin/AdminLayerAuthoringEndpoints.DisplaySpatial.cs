// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerAuthoringEndpoints
{
    private sealed class LayerConfigurationValidationException(string detail) : Exception
    {
        public string Detail { get; } = detail;
    }

    private static Task<IResult> HandleGetDisplay(int storageLayerId, HttpContext context) =>
        ReadLayerConfigurationAsync(storageLayerId, context, resource => DisplayResponse(storageLayerId, resource));

    private static async Task<IResult> HandleSetDisplay(int storageLayerId, LayerDisplayUpdateRequest request, HttpContext context)
    {
        var problem = await WriteLayerConfigurationAsync(storageLayerId, context, resource => ApplyDisplay(resource, request)).ConfigureAwait(false);
        return problem ?? await ReadLayerConfigurationAsync(storageLayerId, context, resource => DisplayResponse(storageLayerId, resource)).ConfigureAwait(false);
    }

    private static Task<IResult> HandleGetSpatial(int storageLayerId, HttpContext context) =>
        ReadLayerConfigurationAsync(storageLayerId, context, resource => SpatialResponse(storageLayerId, resource));

    private static async Task<IResult> HandleSetSpatial(int storageLayerId, LayerSpatialUpdateRequest request, HttpContext context)
    {
        var problem = await WriteLayerConfigurationAsync(storageLayerId, context, resource => ApplySpatial(resource, request)).ConfigureAwait(false);
        return problem ?? await ReadLayerConfigurationAsync(storageLayerId, context, resource => SpatialResponse(storageLayerId, resource)).ConfigureAwait(false);
    }

    private static async Task<IResult> ReadLayerConfigurationAsync(int storageLayerId, HttpContext context,
        Func<MetadataV2Object, IResult> respond)
    {
        var store = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var snapshot = await store.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var target = AdminLayerConfigurationTargets.Resolve(snapshot, storageLayerId);
        return TargetProblem(context, snapshot, target) ?? respond(target.Resource!);
    }

    private static IResult? TargetProblem(
        HttpContext context,
        MetadataV2GraphSnapshot? snapshot,
        MetadataV2StorageResourceResolution target)
    {
        if (target.IsAmbiguous)
            return ProblemDetailsHelpers.CreateAdminProblem(context, 409, target.ConflictDetail!);
        if (target.Resource is null
            || !ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, target.Resource))
            return ProblemDetailsHelpers.CreateAdminProblem(context, 404, "Layer not found.");
        return null;
    }

    private static async Task<IResult?> WriteLayerConfigurationAsync(int storageLayerId, HttpContext context,
        Func<MetadataV2Object, MetadataV2Object> mutate)
    {
        var store = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var previewSnapshot = await store.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var previewTarget = AdminLayerConfigurationTargets.Resolve(previewSnapshot, storageLayerId);
        if (TargetProblem(context, previewSnapshot, previewTarget) is { } previewProblem)
            return previewProblem;

        MetadataV2StorageResourceResolution target;
        try
        {
            target = await AdminLayerConfigurationTargets.WriteAsync(store, storageLayerId, mutate, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (LayerConfigurationValidationException exception)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, 400, exception.Detail);
        }
        var problem = TargetProblem(context, previewSnapshot, target);
        if (problem is not null)
            return problem;
        await context.RequestServices.GetRequiredService<OutputCacheInvalidationService>()
            .InvalidateServiceCatalogAsync(null, null, context.RequestAborted).ConfigureAwait(false);
        return null;
    }

    private static MetadataV2Object ApplyDisplay(MetadataV2Object resource, LayerDisplayUpdateRequest request)
    {
        if (!TryApplyDisplay(resource, request, out var updated, out var error))
        {
            throw new LayerConfigurationValidationException(error!);
        }

        return updated;
    }

    internal static bool TryApplyDisplay(
        MetadataV2Object resource,
        LayerDisplayUpdateRequest request,
        out MetadataV2Object updated,
        out string? error)
    {
        var current = resource.Display ?? new();
        var display = current with
        {
            MinScale = request.ClearMinScale ? null : request.MinScale ?? current.MinScale,
            MaxScale = request.ClearMaxScale ? null : request.MaxScale ?? current.MaxScale,
            DisplayField = request.DisplayField is null ? current.DisplayField : request.DisplayField.Trim(),
            DefaultVisibility = request.DefaultVisibility ?? current.DefaultVisibility,
            Queryable = request.Queryable ?? current.Queryable,
            HasZ = request.HasZ ?? current.HasZ,
            HasM = request.HasM ?? current.HasM
        };
        if (display.MinScale is { } min && (!double.IsFinite(min) || min < 0) ||
            display.MaxScale is { } max && (!double.IsFinite(max) || max < 0))
        {
            updated = resource;
            error = "Scale denominators must be finite and nonnegative.";
            return false;
        }

        if (display.MinScale is > 0 && display.MaxScale is > 0 && display.MinScale < display.MaxScale)
        {
            updated = resource;
            error = "The minimum visible scale denominator must be at least the maximum visible denominator.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(display.DisplayField))
        {
            var field = resource.SchemaFields.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, display.DisplayField, StringComparison.OrdinalIgnoreCase));
            if (field is null)
            {
                updated = resource;
                error = "The display field must name a declared field.";
                return false;
            }

            display = display with { DisplayField = field.Name };
        }
        else if (request.DisplayField is not null)
        {
            display = display with { DisplayField = null };
        }

        var next = resource with { Display = display };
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
                Temporal = string.IsNullOrEmpty(startTimeField)
                    && string.IsNullOrEmpty(endTimeField)
                    && string.IsNullOrEmpty(trackIdField)
                        ? null
                        : new MetadataV2ObjectTemporal
                        {
                            StartTimeField = startTimeField,
                            EndTimeField = endTimeField,
                            TrackIdField = trackIdField,
                            Extent = existingTemporal?.Extent,
                        }
            };
        }

        updated = next;
        error = null;
        return true;
    }

    private static MetadataV2Object ApplySpatial(MetadataV2Object resource, LayerSpatialUpdateRequest request)
    {
        if (request.GeometryType is { } geometryType &&
            (!Enum.IsDefined(geometryType) || geometryType == MetadataV2GeometryType.Unknown))
            throw new LayerConfigurationValidationException("A supported geometry type is required.");
        var current = resource.Spatial ?? new();
        var spatial = current with
        {
            SpatialReference = request.SpatialReference ?? current.SpatialReference,
            GeometryTypeValue = request.GeometryType is { } geometry ? new(geometry) : current.GeometryTypeValue,
            SupportedCrs = request.SupportedCrs ?? current.SupportedCrs,
            StorageCrs = request.ClearStorageCrs ? null : request.StorageCrs ?? current.StorageCrs,
            StorageCrsCoordinateEpoch = request.ClearStorageCrsCoordinateEpoch
                ? null : request.StorageCrsCoordinateEpoch ?? current.StorageCrsCoordinateEpoch
        };
        EnsureRecordedStorageCrsKept(current.StorageCrs, spatial.StorageCrs);
        if (spatial.SpatialReference is { } reference && reference.ResolveSrid() is not > 0)
            throw new LayerConfigurationValidationException("The spatial reference must resolve to a positive SRID.");
        if (spatial.SupportedCrs.Any(crs => crs is null || crs.ResolveSrid() is not > 0) ||
            spatial.StorageCrs is { } storage && storage.ResolveSrid() is not > 0)
            throw new LayerConfigurationValidationException("CRS values must resolve to a positive SRID.");
        if (spatial.StorageCrsCoordinateEpoch is { } epoch && (!double.IsFinite(epoch) || epoch < 0))
            throw new LayerConfigurationValidationException("The coordinate epoch must be finite and nonnegative.");
        return resource with { Spatial = spatial };
    }

    private static void EnsureRecordedStorageCrsKept(MetadataV2SpatialReference? recorded, MetadataV2SpatialReference? requested)
    {
        var recordedSrid = recorded?.ResolveSrid();
        if (recordedSrid is not > 0 || requested?.ResolveSrid() == recordedSrid)
            return;
        throw new LayerConfigurationValidationException(
            "The storage CRS records the SRID the layer's geometry is stored in, and spatial filters are built in it, "
            + "so it cannot be cleared or changed here. To change it, reproject or re-import the data.");
    }

    private static IResult DisplayResponse(int storageLayerId, MetadataV2Object resource)
    {
        var display = resource.Display ?? new();
        var temporal = resource.Temporal;
        return Results.Json(ApiResponse<LayerDisplayResponse>.CreateSuccess(new()
        {
            StorageLayerId = storageLayerId,
            MinScale = display.MinScale,
            MaxScale = display.MaxScale,
            DefaultVisibility = display.DefaultVisibility,
            DisplayField = display.DisplayField,
            Queryable = display.Queryable,
            HasZ = display.HasZ,
            HasM = display.HasM,
            TimeInfo = temporal is not null ? new TimeInfoResponse
            {
                StartTimeField = temporal.StartTimeField,
                EndTimeField = temporal.EndTimeField,
                TrackIdField = temporal.TrackIdField,
            } : null
        }), LayerDisplaySpatialJsonContext.Default.ApiResponseLayerDisplayResponse);
    }

    private static IResult SpatialResponse(int storageLayerId, MetadataV2Object resource)
    {
        var spatial = resource.Spatial ?? new();
        return Results.Json(ApiResponse<LayerSpatialResponse>.CreateSuccess(new()
        {
            StorageLayerId = storageLayerId,
            SpatialReference = spatial.SpatialReference,
            GeometryType = spatial.GeometryType,
            SupportedCrs = spatial.SupportedCrs,
            StorageCrs = spatial.StorageCrs,
            StorageCrsCoordinateEpoch = spatial.StorageCrsCoordinateEpoch
        }), LayerDisplaySpatialJsonContext.Default.ApiResponseLayerSpatialResponse);
    }
}
