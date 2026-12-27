// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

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
        HandleGetSettingsCaps(string serviceName, HttpContext context)
    {
        var services = context.RequestServices;
        var graphProvider = services.GetRequiredService<IMetadataV2GraphProvider>();
        var graphStore = services.GetService<IMetadataV2GraphStore>();
        var logger = services.GetRequiredService<ILogger<ServiceSettingsEndpointsLog>>();
        try
        {
            var snapshot = await GetSnapshotForVisibleServiceAsync(
                context, graphProvider, graphStore, serviceName, context.RequestAborted).ConfigureAwait(false);
            if (!TryResolveVisibleServicesByName(context, snapshot, serviceName, out var matches))
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            var settings = matches.Select(static s => s.Settings).FirstOrDefault(static s => s is not null);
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
            HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<ServiceSettingsEndpointsLog>>();
        try
        {
            var limits = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value ?? new LimitsOptions();
            var requestError = ValidateSettingsCapsRequest(request, limits);
            if (requestError is not null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(requestError));
            }

            var (found, validationError) = await MutateSettingsCapsAsync(serviceName, request, context)
                .ConfigureAwait(false);
            if (!found)
            {
                return TypedResults.NotFound(ApiResponse<object>.Failure($"Service '{serviceName}' not found."));
            }

            if (validationError is not null)
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure(validationError));
            }

            return await ReloadSettingsCapsAsync(context, serviceName).ConfigureAwait(false);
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

    private static async Task<(bool Found, string? ValidationError)> MutateSettingsCapsAsync(
        string serviceName,
        UpdateServiceSettingsCapsRequest request,
        HttpContext context)
    {
        var graphStore = context.RequestServices.GetRequiredService<IMetadataV2GraphStore>();
        var patch = new SettingsCapsPatch(serviceName, request, context);
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await graphStore.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
            var (updated, validationError) = TryMergeSettingsCaps(snapshot.Graph, patch);
            if (validationError is not null)
            {
                return (true, validationError);
            }

            if (updated is null)
            {
                return (false, null);
            }

            try
            {
                _ = await graphStore.SaveAsync(updated, snapshot.Etag, context.RequestAborted).ConfigureAwait(false);
                return (true, null);
            }
            catch (Exception ex) when (IsEtagMismatch(ex) && attempt < MetadataMutationMaxAttempts)
            {
                // Concurrent etag bump — re-read, revalidate, and re-apply against the fresh snapshot.
            }
        }
    }

    private sealed record SettingsCapsPatch(
        string ServiceName,
        UpdateServiceSettingsCapsRequest Request,
        HttpContext Context);

    private static (MetadataV2Graph? Updated, string? ValidationError) TryMergeSettingsCaps(
        MetadataV2Graph graph,
        SettingsCapsPatch patch)
    {
        var services = graph.Services.ToArray();
        var mutatedAny = false;
        for (var i = 0; i < services.Length; i++)
        {
            if (!string.Equals(services[i].Metadata.Name, patch.ServiceName, StringComparison.OrdinalIgnoreCase)
                || !ServiceResourceValidationHelpers.IsAdminServiceTenantVisible(patch.Context, services[i]))
            {
                continue;
            }

            var merged = ApplySettingsCaps(services[i].Settings, patch.Request);
            if (merged.MaxRecordCount.HasValue
                && merged.DefaultRecordCount.HasValue
                && merged.DefaultRecordCount.Value > merged.MaxRecordCount.Value)
            {
                return (null, "defaultRecordCount must not exceed maxRecordCount.");
            }

            services[i] = services[i] with { Settings = merged };
            mutatedAny = true;
        }

        return (mutatedAny ? graph with { Services = services, Revision = graph.Revision + 1 } : null, null);
    }

    private static async Task<Ok<ApiResponse<ServiceSettingsCapsResponse>>> ReloadSettingsCapsAsync(
        HttpContext context,
        string serviceName)
    {
        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var logger = context.RequestServices.GetRequiredService<ILogger<ServiceSettingsEndpointsLog>>();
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

    private static string? ValidateSettingsCapsRequest(UpdateServiceSettingsCapsRequest request, LimitsOptions limits)
    {
        var maxQueryTimeoutMs = limits.Query.QueryTimeout > TimeSpan.Zero
            ? (long)limits.Query.QueryTimeout.TotalMilliseconds
            : (long?)null;
        ReadOnlySpan<(string Label, long? Value, long? Ceiling)> checks =
        [
            ("maxRecordCount", request.MaxRecordCount, limits.Query.MaxRecordCount),
            ("defaultRecordCount", request.DefaultRecordCount, limits.Query.MaxRecordCount),
            ("maxFeaturesPerLayer", request.MaxFeaturesPerLayer, limits.MaxFeatures),
            ("queryTimeoutMs", request.QueryTimeoutMs, maxQueryTimeoutMs),
            ("maxEditsPerTransaction", request.MaxEditsPerTransaction, limits.Edits.MaxEditsPerTransaction),
            ("maxPayloadBytes", request.MaxPayloadBytes, limits.Edits.MaxPayloadSize),
            ("maxAttachmentSizeBytes", request.MaxAttachmentSizeBytes, limits.Attachments.MaxAttachmentSize),
        ];
        foreach (var (label, value, ceiling) in checks)
        {
            if (value is <= 0)
            {
                return $"{label} must be greater than zero.";
            }

            if (value.HasValue && ceiling is > 0 && value.Value > ceiling.Value)
            {
                return $"{label} must not exceed server limit ({ceiling.Value}).";
            }
        }

        if (request.SupportedFormats is not null &&
            request.SupportedFormats.Any(string.IsNullOrWhiteSpace))
        {
            return "supportedFormats entries must not be empty or whitespace.";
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
