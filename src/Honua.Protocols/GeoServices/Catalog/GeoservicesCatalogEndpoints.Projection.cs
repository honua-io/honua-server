// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.ImageServer;

namespace Honua.Protocols.GeoServices.Catalog;

internal static partial class GeoservicesCatalogEndpoints
{
    internal static async Task<ServiceDirectoryProjection> BuildServiceDirectoryProjectionAsync(
        HttpContext context,
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ILicenseStatusProvider licenseStatusProvider,
        ILogger logger,
        MetadataV2GraphSnapshot? scopedSnapshot = null,
        bool featureMapOnly = false,
        string? serviceName = null)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var snapshot = scopedSnapshot ?? await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<ServiceDirectoryEntry>();
        var deniedDecisions = new List<AccessDecision>();
        var imageServerServices = new List<ImageServerProbeCandidate>();
        var successfulImageServerProbes = 0;
        var failedImageServerProbes = 0;
        var offlineSyncEnabled = CapabilityFlagOptions.IsExperimentalEnabled(
            context.RequestServices.GetRequiredService<IConfiguration>(),
            "sync.offline");

        foreach (var service in snapshot.Graph.Services.OrderBy(static s => s.Metadata.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!service.IsRoutable()
                || (serviceName is not null && !string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var directoryTypes = MapDirectoryTypes(service);
            if (featureMapOnly)
            {
                directoryTypes = directoryTypes.Where(static type =>
                    type is FeatureServerProtocolName or MapServerProtocolName).ToList();
            }
            if (directoryTypes.Count == 0)
            {
                continue;
            }

            var visibleResources = new List<MetadataV2Object>();
            foreach (var resource in snapshot.PublicationsForService(service.Metadata.Id)
                .Where(snapshot.IsAdvertisedAndRoutable)
                .Where(publication => TenantScopeHelpers.IsPublicationVisible(
                    context, publication, snapshot.ResolveResource(publication), service))
                .Select(snapshot.ResolveResource)
                .OfType<MetadataV2Object>())
            {
                var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
                    context, resource, service, AuthorizationOperation.Metadata, cancellationToken).ConfigureAwait(false);
                if (!decision.IsAllowed)
                {
                    deniedDecisions.Add(decision);
                    continue;
                }

                if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, resource, cancellationToken)
                        .ConfigureAwait(false) is { } callerResource)
                {
                    visibleResources.Add(callerResource);
                }
                else
                {
                    deniedDecisions.Add(AccessDecision.Forbidden(AccessPolicyHelpers.AccessForbiddenMessage));
                }
            }

            if (visibleResources.Count == 0)
            {
                var gpDecision = directoryTypes.Contains(GPServerProtocolName, StringComparer.Ordinal)
                    ? await EvaluateLayerlessGpServerAsync(context, service, cancellationToken).ConfigureAwait(false)
                    : null;
                if (gpDecision is { IsAllowed: false } denied)
                {
                    deniedDecisions.Add(denied);
                }

                if (gpDecision is not { IsAllowed: true })
                {
                    continue;
                }

                directoryTypes = [GPServerProtocolName];
            }

            foreach (var directoryType in directoryTypes)
            {
                if (string.Equals(directoryType, ImageServerProtocolName, StringComparison.Ordinal))
                {
                    imageServerServices.Add(new ImageServerProbeCandidate(service, visibleResources));
                    continue;
                }

                entries.Add(GeoServicesCatalogDirectory.CreateEntry(snapshot.Graph, service, directoryType, baseUrl) with
                {
                    SoapCapabilities = string.Equals(directoryType, FeatureServerProtocolName, StringComparison.Ordinal)
                        ? FeatureServer.FeatureServerEndpoints.BuildListedServiceCapabilitiesV2(
                            await FeatureServer.FeatureServerEndpoints.ResolveListedWritersAsync(
                                context, new(service, snapshot, visibleResources), cancellationToken).ConfigureAwait(false), offlineSyncEnabled)
                        : null
                });
            }
        }

        if (imageServerServices.Count > 0)
        {
            var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context);
            var imageServerEntries = new ServiceDirectoryEntry?[imageServerServices.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, imageServerServices.Count),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                async (index, ct) =>
                {
                    var candidate = imageServerServices[index];
                    var service = candidate.Service;
                    try
                    {
                        var probe = await GetImageServerLayerIdAsync(
                            new(snapshot, service, candidate.VisibleResources, tenantId), rasterStore, logger, ct).ConfigureAwait(false);
                        if (probe.AllLookupsFailed)
                        {
                            Interlocked.Increment(ref failedImageServerProbes);
                        }
                        else
                        {
                            Interlocked.Increment(ref successfulImageServerProbes);
                        }
                        if (probe.LayerId is not null)
                        {
                            imageServerEntries[index] = GeoServicesCatalogDirectory.CreateEntry(
                                snapshot.Graph, service, ImageServerProtocolName, baseUrl);
                        }
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
                    {
                        Interlocked.Increment(ref failedImageServerProbes);
                        GeoservicesCatalogEndpointLogging.LogRasterProbeFailed(logger, service.Metadata.Name, exception);
                    }
                }).ConfigureAwait(false);

            entries.AddRange(imageServerEntries.OfType<ServiceDirectoryEntry>());
            entries.Sort(ServiceDirectoryEntryComparer);
        }

        if (!featureMapOnly && await AppendSceneServerEntriesAsync(
                context,
                entries,
                licenseStatusProvider,
                baseUrl,
                cancellationToken).ConfigureAwait(false))
        {
            entries.Sort(ServiceDirectoryEntryComparer);
        }

        if (!featureMapOnly)
        {
            AppendGeocodeServerEntry(context, entries, baseUrl, logger);
        }

        // A fully denied directory (no visible entry, including a public locator) must
        // stay an access error. The built-in print service is public, so it is added
        // only after that decision and before the name filter.
        var directoryDenied = entries.Count == 0 && deniedDecisions.Count > 0;
        if (!featureMapOnly && !directoryDenied)
        {
            entries.Add(PrintingToolsServiceCatalog.CreateEntry(baseUrl));
        }

        // A public locator or scene elsewhere must not suppress a service authentication challenge.
        if (serviceName is not null)
        {
            entries.RemoveAll(entry => !string.Equals(entry.LogicalName ?? entry.Name, serviceName, StringComparison.OrdinalIgnoreCase));
        }

        // A graph can contain more than one publication/service record that projects to
        // the same GSR directory name and type. GSR clients treat the directory key as
        // (name,type); returning duplicates makes authenticated discovery ambiguous and can
        // cause SDKs to open the same service twice.
        entries = DeduplicateServiceDirectoryEntries(entries);

        IResult? accessError = null;
        int? accessStatusCode = null;
        if (entries.Count == 0 && deniedDecisions.Count > 0)
        {
            var requiresAuthentication = deniedDecisions.Any(static decision => decision.RequiresAuthentication);
            accessStatusCode = requiresAuthentication
                ? StatusCodes.Status401Unauthorized
                : StatusCodes.Status403Forbidden;
            accessError = requiresAuthentication
                ? StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage)
                : StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        return new ServiceDirectoryProjection(
            entries,
            accessError,
            accessStatusCode,
            imageServerServices.Count > 0 && successfulImageServerProbes == 0 && failedImageServerProbes > 0)
        {
            AnyImageServerProbeFailed = failedImageServerProbes > 0
        };
    }

    private static List<ServiceDirectoryEntry> DeduplicateServiceDirectoryEntries(
        IEnumerable<ServiceDirectoryEntry> source)
    {
        var result = new List<ServiceDirectoryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        result.AddRange(source
            .OrderBy(static entry => entry, Comparer<ServiceDirectoryEntry>.Create(ServiceDirectoryEntryComparer))
            .Where(entry => seen.Add($"{entry.Name}\u0000{entry.Type}")));

        return result;
    }

    private static int ServiceDirectoryEntryComparer(ServiceDirectoryEntry left, ServiceDirectoryEntry right)
    {
        var nameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        return nameComparison != 0
            ? nameComparison
            : StringComparer.Ordinal.Compare(left.Type, right.Type);
    }

    // A GPServer with no layer is listed only when its route would admit the caller, so the
    // check uses the same Query operation as the GPServer service gate. A service outside the
    // request tenant returns null and is skipped, so an otherwise empty directory stays a 200.
    private static async Task<AccessDecision?> EvaluateLayerlessGpServerAsync(
        HttpContext context,
        MetadataV2Service service,
        CancellationToken cancellationToken)
    {
        if (!MetadataV2TenantVisibility.IsVisibleToTenant(service, TenantScopeHelpers.ResolveRequestTenantId(context)))
        {
            return null;
        }

        return await AccessPolicyHelpers.EvaluateServiceQueryAccessAsync(
            context, service, cancellationToken).ConfigureAwait(false);
    }

    private static List<string> MapDirectoryTypes(MetadataV2Service service)
    {
        return service.Protocols
            .Select(protocol => TryMapServiceType(protocol, out var directoryType) ? directoryType : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    // Non-GSR protocols return no directory type because OGC API Features, STAC, and the other protocols have their own catalogs.
    private static bool TryMapServiceType(string? primaryProtocol, out string directoryType)
    {
        switch (primaryProtocol)
        {
            case FeatureServerProtocolName:
                directoryType = "FeatureServer";
                return true;
            case MapServerProtocolName:
                directoryType = "MapServer";
                return true;
            case ImageServerProtocolName:
                directoryType = "ImageServer";
                return true;
            case GPServerProtocolName:
                directoryType = "GPServer";
                return true;
            case VectorTileServerProtocolName:
                directoryType = "VectorTileServer";
                return true;
            case SceneServerProtocolName:
                // GSR I3S SceneServer. Hosted scenes are not part of the
                // MetadataV2 graph (they live in the scene registry), so this
                // case is only reachable if a future graph-backed scene producer
                // sets SceneServer as its primary protocol; the scene-registry
                // entries are appended separately in AppendSceneServerEntriesAsync.
                directoryType = "SceneServer";
                return true;
            default:
                directoryType = string.Empty;
                return false;
        }
    }
}
