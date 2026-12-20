// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class ServiceSettingsEndpoints
{
    private static void MapServiceSettingsCapsEndpoints(IEndpointRouteBuilder group)
    {
        group.MapGet("/{serviceName}/settings-caps", HandleGetSettingsCaps)
            .RequireAdminAuthorization()
            .WithDisplayName("Get Service Settings Caps")
            .Produces<ApiResponse<ServiceSettingsCapsResponse>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound);

        group.MapPut("/{serviceName}/settings-caps", HandleUpdateSettingsCaps)
            .RequireAdminAuthorization()
            .WithDisplayName("Update Service Settings Caps")
            .Produces<ApiResponse<ServiceSettingsCapsResponse>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound);
    }

    internal static async Task<Results<Ok<ApiResponse<ServiceSettingsCapsResponse>>, NotFound<ApiResponse<object>>, ProblemHttpResult>>
        HandleGetSettingsCaps(
            string serviceName,
            [FromServices] IMetadataV2GraphProvider graphProvider,
            [FromServices] IMetadataV2GraphStore? graphStore,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var snapshot = await GetSnapshotForVisibleServiceAsync(
                context, graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            if (!TryResolveVisibleServicesByName(context, snapshot, serviceName, out var services))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            var settings = services.Select(static s => s.Settings).FirstOrDefault(static s => s is not null);
            context.Response.Headers.ETag = snapshot.Etag;
            return TypedResults.Ok(ApiResponse<ServiceSettingsCapsResponse>.CreateSuccess(
                BuildSettingsCapsResponse(serviceName, settings)));
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.GetServiceSettingsCapsFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), ex);
            return TypedResults.Problem(
                title: "Service settings caps retrieval failed",
                detail: "An internal error occurred while retrieving service settings caps.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    internal static async Task<Results<Ok<ApiResponse<ServiceSettingsCapsResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>, ProblemHttpResult>>
        HandleUpdateSettingsCaps(
            string serviceName,
            UpdateServiceSettingsCapsRequest request,
            [FromServices] IMetadataV2GraphProvider graphProvider,
            [FromServices] IMetadataV2GraphStore graphStore,
            ILogger<ServiceSettingsEndpointsLog> logger,
            HttpContext context)
    {
        try
        {
            var snapshot = await GetSnapshotForVisibleServiceAsync(
                context, graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            if (!TryResolveVisibleServicesByName(context, snapshot, serviceName, out var services))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            var existing = services.Select(static s => s.Settings).FirstOrDefault(static s => s is not null);
            var validationError = ValidateSettingsCaps(request, existing);
            if (validationError is not null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError));
            }

            var mutated = await MutateServicesByNameAsync(
                new ServiceMutation(
                    graphStore,
                    serviceName,
                    svc => svc with { Settings = ApplySettingsCaps(svc.Settings, request) },
                    svc => ServiceResourceValidationHelpers.IsAdminServiceTenantVisible(context, svc)),
                context.RequestAborted).ConfigureAwait(false);
            if (!mutated)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            return await ReloadSettingsCapsAsync(context, graphProvider, serviceName, logger).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnexpectedFailure(ex))
        {
            ServiceSettingsLog.UpdateServiceSettingsCapsFailed(logger, LogValueRedactor.SanitizeForLog(serviceName), ex);
            return TypedResults.Problem(
                title: "Service settings caps update failed",
                detail: "An internal error occurred while updating service settings caps.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<Ok<ApiResponse<ServiceSettingsCapsResponse>>> ReloadSettingsCapsAsync(
        HttpContext context,
        IMetadataV2GraphProvider graphProvider,
        string serviceName,
        ILogger<ServiceSettingsEndpointsLog> logger)
    {
        await InvalidateServiceCatalogCacheAsync(context, graphProvider, serviceName, logger).ConfigureAwait(false);
        var refreshed = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        TryResolveVisibleServicesByName(context, refreshed, serviceName, out var updatedServices);
        var updatedSettings = (updatedServices ?? Array.Empty<MetadataV2Service>())
            .Select(static s => s.Settings)
            .FirstOrDefault(static s => s is not null);
        context.Response.Headers.ETag = refreshed.Etag;
        return TypedResults.Ok(ApiResponse<ServiceSettingsCapsResponse>.CreateSuccess(
            BuildSettingsCapsResponse(serviceName, updatedSettings)));
    }

    internal static string? ValidateSettingsCaps(
        UpdateServiceSettingsCapsRequest request,
        MetadataV2ServiceSettings? existing = null)
    {
        var nonNegativeError = ValidateNonNegativeCaps(request);
        if (nonNegativeError is not null)
        {
            return nonNegativeError;
        }

        var effectiveMax = request.MaxRecordCount ?? existing?.MaxRecordCount;
        var effectiveDefault = request.DefaultRecordCount ?? existing?.DefaultRecordCount;
        if (effectiveMax.HasValue && effectiveDefault.HasValue && effectiveDefault.Value > effectiveMax.Value)
        {
            return "defaultRecordCount must not exceed maxRecordCount.";
        }

        if (request.SupportedFormats is not null &&
            request.SupportedFormats.Any(string.IsNullOrWhiteSpace))
        {
            return "supportedFormats entries must not be empty or whitespace.";
        }

        return null;
    }

    private static string? ValidateNonNegativeCaps(UpdateServiceSettingsCapsRequest request)
    {
        ReadOnlySpan<(string Label, long? Value)> checks =
        [
            ("maxRecordCount", request.MaxRecordCount),
            ("defaultRecordCount", request.DefaultRecordCount),
            ("maxFeaturesPerLayer", request.MaxFeaturesPerLayer),
            ("queryTimeoutMs", request.QueryTimeoutMs),
            ("maxEditsPerTransaction", request.MaxEditsPerTransaction),
            ("maxPayloadBytes", request.MaxPayloadBytes),
            ("maxAttachmentSizeBytes", request.MaxAttachmentSizeBytes),
        ];
        foreach (var (label, value) in checks)
        {
            if (value is < 0)
            {
                return $"{label} must be zero or greater.";
            }
        }

        return null;
    }

    private static MetadataV2ServiceSettings ApplySettingsCaps(
        MetadataV2ServiceSettings? existing,
        UpdateServiceSettingsCapsRequest request)
    {
        var current = existing ?? new MetadataV2ServiceSettings();
        var supportedFormats = request.SupportedFormats is null
            ? current.SupportedFormats
            : request.SupportedFormats
                .Select(static f => f.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        return current with
        {
            MaxRecordCount = request.MaxRecordCount ?? current.MaxRecordCount,
            DefaultRecordCount = request.DefaultRecordCount ?? current.DefaultRecordCount,
            MaxFeaturesPerLayer = request.MaxFeaturesPerLayer ?? current.MaxFeaturesPerLayer,
            QueryTimeoutMs = request.QueryTimeoutMs ?? current.QueryTimeoutMs,
            MaxEditsPerTransaction = request.MaxEditsPerTransaction ?? current.MaxEditsPerTransaction,
            MaxPayloadBytes = request.MaxPayloadBytes ?? current.MaxPayloadBytes,
            SupportedFormats = supportedFormats,
            DefaultFormat = NormalizeOptionalText(request.DefaultFormat, current.DefaultFormat),
            DefaultTileMatrixSet = NormalizeOptionalText(request.DefaultTileMatrixSet, current.DefaultTileMatrixSet),
            SupportsAttachments = request.SupportsAttachments ?? current.SupportsAttachments,
            MaxAttachmentSizeBytes = request.MaxAttachmentSizeBytes ?? current.MaxAttachmentSizeBytes,
        };
    }

    private static string? NormalizeOptionalText(string? requested, string? current)
        => requested is null
            ? current
            : (string.IsNullOrWhiteSpace(requested) ? null : requested.Trim());

    private static ServiceSettingsCapsResponse BuildSettingsCapsResponse(
        string serviceName,
        MetadataV2ServiceSettings? settings)
    {
        var s = settings ?? new MetadataV2ServiceSettings();
        return new ServiceSettingsCapsResponse
        {
            ServiceName = serviceName,
            MaxRecordCount = s.MaxRecordCount,
            DefaultRecordCount = s.DefaultRecordCount,
            MaxFeaturesPerLayer = s.MaxFeaturesPerLayer,
            QueryTimeoutMs = s.QueryTimeoutMs,
            MaxEditsPerTransaction = s.MaxEditsPerTransaction,
            MaxPayloadBytes = s.MaxPayloadBytes,
            SupportedFormats = s.SupportedFormats,
            DefaultFormat = s.DefaultFormat,
            DefaultTileMatrixSet = s.DefaultTileMatrixSet,
            SupportsAttachments = s.SupportsAttachments,
            MaxAttachmentSizeBytes = s.MaxAttachmentSizeBytes,
        };
    }
}
