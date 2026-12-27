// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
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

            context.Response.Headers.ETag = snapshot.Etag;
            return TypedResults.Ok(ApiResponse<ServiceSettingsCapsResponse>.CreateSuccess(
                BuildSettingsCapsResponse(serviceName, matches)));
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
            var (updated, validationError) = TryMergeSettingsCaps(snapshot, patch);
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
        MetadataV2GraphSnapshot snapshot,
        SettingsCapsPatch patch)
    {
        var graph = snapshot.Graph;
        var matching = graph.Services
            .Where(svc =>
                string.Equals(svc.Metadata.Name, patch.ServiceName, StringComparison.OrdinalIgnoreCase)
                && ServiceResourceValidationHelpers.IsAdminServiceTenantVisible(patch.Context, svc))
            .ToArray();
        if (matching.Length == 0)
        {
            return (null, null);
        }

        if (patch.Request.SyncEnabled == true
            && ValidateSyncEnablement(snapshot, matching, patch.ServiceName) is { } syncError)
        {
            return (null, syncError);
        }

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

            var nextOptions = services[i].Options;
            if (patch.Request.SyncEnabled == true && IsFeatureServerService(graph, services[i]))
            {
                nextOptions = AddSyncCapability(nextOptions);
            }
            else if (patch.Request.SyncEnabled == false)
            {
                // Disabling removes any stale Sync token across matching visible services.
                nextOptions = RemoveSyncCapability(nextOptions);
            }

            services[i] = services[i] with { Settings = merged, Options = nextOptions };
            mutatedAny = true;
        }

        return (mutatedAny ? graph with { Services = services, Revision = graph.Revision + 1 } : null, null);
    }

    private static string? ValidateSyncEnablement(
        MetadataV2GraphSnapshot snapshot,
        IReadOnlyList<MetadataV2Service> matchingServices,
        string serviceName)
    {
        var graph = snapshot.Graph;
        var featureServices = matchingServices
            .Where(svc => IsFeatureServerService(graph, svc))
            .ToArray();
        if (featureServices.Length == 0)
        {
            return $"Service '{serviceName}' does not expose FeatureServer and cannot enable offline sync.";
        }

        var resourcesById = graph.Resources.ToDictionary(static r => r.Metadata.Id, StringComparer.Ordinal);
        var replicableLayerCount = 0;
        foreach (var service in featureServices)
        {
            var (count, error) = ValidateServiceLayersForSync(snapshot, service, resourcesById, serviceName);
            if (error is not null)
            {
                return error;
            }

            replicableLayerCount += count;
        }

        return replicableLayerCount == 0
            ? $"Service '{serviceName}' has no feature or table layers that can be replicated."
            : null;
    }

    private static (int LayerCount, string? Error) ValidateServiceLayersForSync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        Dictionary<string, MetadataV2Object> resourcesById,
        string serviceName)
    {
        var count = 0;
        foreach (var publication in snapshot.Index.PublicationsByService[service.Metadata.Id])
        {
            if (!resourcesById.TryGetValue(publication.ResourceId, out var resource)
                || resource.Type is not (MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table))
            {
                continue;
            }

            count++;
            var binding = snapshot.ResolveStorageBinding(publication);
            if (binding is not null && !FeatureStorageMapping.IsServerManagedTable(resource, binding))
            {
                var layerLabel = publication.LayerIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    ?? publication.Metadata.Name;
                return (count, $"Layer {layerLabel} in service '{serviceName}' is published from a table in a connected database or non-managed storage and cannot be replicated, because changes to that table are not tracked for sync.");
            }
        }

        return (count, null);
    }

    private static bool HasSyncCapability(MetadataV2Service service)
        => ReadServiceCapabilities(service.Options)
            .Any(static capability => capability.Equals("Sync", StringComparison.OrdinalIgnoreCase));

    private static List<string> ReadServiceCapabilities(IReadOnlyDictionary<string, JsonElement>? options)
    {
        if (options is not null
            && options.TryGetValue("capabilities", out var element)
            && element.ValueKind == JsonValueKind.Array)
        {
            var list = element.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString())
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value!)
                .ToList();
            if (list.Count > 0)
            {
                return list;
            }
        }

        return ["Query"];
    }

    private static Dictionary<string, JsonElement> AddSyncCapability(
        IReadOnlyDictionary<string, JsonElement>? existingOptions)
    {
        var capabilities = ReadServiceCapabilities(existingOptions);
        if (!capabilities.Any(static c => c.Equals("Sync", StringComparison.OrdinalIgnoreCase)))
        {
            capabilities.Add("Sync");
        }

        return WriteServiceCapabilities(existingOptions, capabilities);
    }

    private static Dictionary<string, JsonElement> RemoveSyncCapability(
        IReadOnlyDictionary<string, JsonElement>? existingOptions)
    {
        var capabilities = ReadServiceCapabilities(existingOptions);
        capabilities.RemoveAll(static c => c.Equals("Sync", StringComparison.OrdinalIgnoreCase));
        if (capabilities.Count == 0)
        {
            capabilities.Add("Query");
        }

        return WriteServiceCapabilities(existingOptions, capabilities);
    }

    private static Dictionary<string, JsonElement> WriteServiceCapabilities(
        IReadOnlyDictionary<string, JsonElement>? existingOptions,
        List<string> capabilities)
    {
        var nextOptions = existingOptions is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(existingOptions, StringComparer.Ordinal);
        nextOptions["capabilities"] = JsonSerializer.SerializeToElement(
            capabilities.ToArray(),
            ServiceSettingsJsonContext.Default.StringArray);
        return nextOptions;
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
        var refreshedList = updatedServices ?? Array.Empty<MetadataV2Service>();
        context.Response.Headers.ETag = refreshed.Etag;
        return TypedResults.Ok(ApiResponse<ServiceSettingsCapsResponse>.CreateSuccess(
            BuildSettingsCapsResponse(serviceName, refreshedList)));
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
        IReadOnlyList<MetadataV2Service> matches)
    {
        var s = matches.Select(static service => service.Settings).FirstOrDefault(static settings => settings is not null)
            ?? new MetadataV2ServiceSettings();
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
            SyncEnabled = matches.Any(HasSyncCapability),
        };
    }
}
