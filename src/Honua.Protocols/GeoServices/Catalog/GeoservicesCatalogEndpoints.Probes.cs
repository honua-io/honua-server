// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Shared.Services;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.GeocodeServer;
using Honua.Protocols.GeoServices.ImageServer;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.Catalog;

internal static partial class GeoservicesCatalogEndpoints
{
    private static void AppendGeocodeServerEntry(
        HttpContext context, List<ServiceDirectoryEntry> entries, string baseUrl, ILogger logger)
    {
        try
        {
            var options = context.RequestServices.GetService<IOptions<GeocodingConfiguration>>()?.Value;
            if (options is not { Enabled: true } || string.IsNullOrWhiteSpace(options.DefaultProvider))
            {
                return;
            }

            var provider = context.RequestServices.GetService<IGeocodeProviderRegistry>()?.GetProvider(options.DefaultProvider);
            if (provider is null)
            {
                return;
            }

            var capabilities = GeocodeServerCapabilities.ApplyLicense(
                provider.Capabilities, context.RequestServices.GetRequiredService<ILicenseEntitlementService>());
            var instanceBase = WithConventionalInstancePath(baseUrl);
            entries.Add(new ServiceDirectoryEntry
            {
                Name = options.LocatorName,
                Type = GeocodeServerProtocolName,
                Url = $"{instanceBase}/rest/services/{Uri.EscapeDataString(options.LocatorName)}/{GeocodeServerProtocolName}",
                SoapCapabilities = GeocodeServerCapabilities.Format(capabilities)
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            // Provider factories are optional dependencies. A broken locator must not
            // hide otherwise accessible feature, map, raster, or scene services.
            GeoservicesCatalogEndpointLogging.LogGeocodeProjectionFailed(logger, exception);
        }
    }

    private static async Task<bool> AppendSceneServerEntriesAsync(
        HttpContext context,
        List<ServiceDirectoryEntry> entries,
        ILicenseStatusProvider licenseStatusProvider,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        if (licenseStatusProvider.GetCurrentStatus().Edition < HonuaEdition.Enterprise)
        {
            return false;
        }

        var registration = context.RequestServices.GetService<ISceneRegistrationService>();
        if (registration is null)
        {
            return false;
        }

        var registered = await registration.ListAsync(includeInactive: false, cancellationToken).ConfigureAwait(false);

        // The directory names a scene only for a caller its SceneServer would serve.
        var scenes = registered
            .Where(scene => SceneReadAccess.IsReadable(context, SceneServingProjection.ToAccessPolicy(scene)))
            .ToArray();
        if (scenes.Length == 0)
        {
            return false;
        }

        AddSceneServerEntries(entries, scenes, baseUrl);
        return true;
    }

    private static void AddSceneServerEntries(
        List<ServiceDirectoryEntry> entries,
        IEnumerable<SceneDatasetRecord> scenes,
        string baseUrl)
    {
        foreach (var scene in scenes)
        {
            var escapedSceneId = Uri.EscapeDataString(scene.Id);
            entries.Add(new ServiceDirectoryEntry
            {
                Name = scene.Name,
                StandaloneServiceId = scene.Id,
                Type = SceneServerProtocolName,
                Url = $"{baseUrl}/rest/services/{escapedSceneId}/SceneServer"
            });
        }

    }

    private readonly record struct ImageServerProbeRequest(
        MetadataV2GraphSnapshot Snapshot,
        MetadataV2Service Service,
        IReadOnlyCollection<MetadataV2Object> VisibleResources,
        string? TenantId);

    private static async Task<ImageServerProbeResult> GetImageServerLayerIdAsync(
        ImageServerProbeRequest request,
        IRasterStore rasterStore,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var (snapshot, service, visibleResources, tenantId) = request;
        var visibleResourceIds = visibleResources
            .Select(static resource => resource.Metadata.Id)
            .ToHashSet(StringComparer.Ordinal);
        var successfulLookups = 0;
        var failedLookups = 0;
        foreach (var publication in snapshot.PublicationsForService(service.Metadata.Id))
        {
            if (!snapshot.IsRoutable(publication, ServiceProtocols.ImageServer)
                || !MetadataV2TenantVisibility.IsVisibleToTenant(publication, snapshot.ResolveResource(publication), service, tenantId)
                || !visibleResourceIds.Contains(publication.ResourceId)
                || publication.LayerIndex is not { } layerIndex
                || snapshot.ResolveStorageLayerId(publication) is not { } storageLayerId)
            {
                continue;
            }

            try
            {
                var raster = await rasterStore.GetPrimaryRasterInfoAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
                successfulLookups++;
                if (raster is not null)
                {
                    return new ImageServerProbeResult(layerIndex, AllLookupsFailed: false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
            {
                failedLookups++;
                GeoservicesCatalogEndpointLogging.LogRasterProbeFailed(logger, service.Metadata.Name, exception);
            }
        }

        return new ImageServerProbeResult(
            LayerId: null,
            AllLookupsFailed: failedLookups > 0 && successfulLookups == 0);
    }
}
