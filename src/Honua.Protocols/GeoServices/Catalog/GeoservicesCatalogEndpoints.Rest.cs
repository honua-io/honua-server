// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.ImageServer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.Catalog;

internal static partial class GeoservicesCatalogEndpoints
{
    private static async Task<IResult> HandleGetPrintingToolsServiceNode(HttpContext context, string? f)
    {
        f = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "f", f, context.RequestAborted).ConfigureAwait(false);
        if (!IsSupportedFormat(f))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        return PrintingToolsDirectory(context);
    }

    private static IResult PrintingToolsDirectory(HttpContext context)
    {
        var response = new ServicesDirectoryResponse
        {
            Folders = [],
            Services = [PrintingToolsServiceCatalog.CreateEntry(BaseUrlResolver.GetBaseUrl(context))]
        };
        return Results.Json(response, GeoservicesCatalogJsonContext.Default.ServicesDirectoryResponse, contentType: JsonContentType);
    }

    private static async Task<IResult> HandleGetServicesDirectory(
        HttpContext context,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IRasterStore rasterStore,
        [FromServices] ILicenseStatusProvider licenseStatusProvider,
        [FromServices] ILogger<GeoservicesCatalogLog> logger)
    {
        f = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "f", f, context.RequestAborted).ConfigureAwait(false);
        if (!IsSupportedFormat(f))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        var (scopedSnapshot, cacheSlot, hit) = await GeoservicesCatalogCacheHelper
            .TryLookupAnonymousDirectoryAsync(context, graphProvider, licenseStatusProvider)
            .ConfigureAwait(false);
        if (hit is not null)
        {
            return hit.ToResult();
        }

        var projection = await BuildServiceDirectoryProjectionAsync(
            context, graphProvider, rasterStore, licenseStatusProvider, logger, scopedSnapshot).ConfigureAwait(false);
        if (projection.AccessError is not null)
        {
            AppendChallengeIfUnauthorized(context, projection.AccessStatusCode);
            return projection.AccessError;
        }

        return FormatServicesDirectoryResult(context, projection, cacheSlot);
    }

    private static IResult FormatServicesDirectoryResult(
        HttpContext context,
        ServiceDirectoryProjection projection,
        DirectoryCacheSlot? cacheSlot)
    {
        var response = new ServicesDirectoryResponse
        {
            Folders = GeoServicesCatalogDirectory.FolderNames(projection.Entries),
            Services = GeoServicesCatalogDirectory.InFolder(projection.Entries, null)
        };
        var logger = context.RequestServices.GetRequiredService<ILogger<GeoservicesCatalogLog>>();
        GeoservicesCatalogEndpointLogging.LogServicesDirectoryReturned(logger, response.Services.Length);
        return cacheSlot is { } activeSlot && !projection.AnyImageServerProbeFailed
            ? GeoservicesCatalogCacheHelper.StoreAndReturn(context, activeSlot, response)
            : Results.Json(response, GeoservicesCatalogJsonContext.Default.ServicesDirectoryResponse, contentType: JsonContentType);
    }

    private static async Task<IResult> HandleGetServiceFolder(
        HttpContext context,
        string folderName,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider,
        [FromServices] IRasterStore rasterStore,
        [FromServices] ILicenseStatusProvider licenseStatusProvider,
        [FromServices] ILogger<GeoservicesCatalogLog> logger)
    {
        f = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "f", f, context.RequestAborted).ConfigureAwait(false);
        if (!IsSupportedFormat(f))
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");

        var serviceLeaf = context.Request.RouteValues["serviceId"]?.ToString();
        if (serviceLeaf is null && PrintingToolsServiceCatalog.IsFolder(folderName))
            return PrintingToolsDirectory(context);

        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var projection = await BuildServiceDirectoryProjectionAsync(
            context, graphProvider, rasterStore, licenseStatusProvider, logger, snapshot).ConfigureAwait(false);
        var entries = serviceLeaf is null
            ? GeoServicesCatalogDirectory.InFolder(projection.Entries, folderName) : [];
        if (entries.Length == 0 && serviceLeaf is null)
        {
            entries = projection.Entries.Where(entry => entry.LogicalName is null && entry.FolderName is null &&
                (string.Equals(entry.StandaloneServiceId, folderName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(entry.Name, folderName, StringComparison.OrdinalIgnoreCase))).ToArray();
        }
        if (entries.Length == 0)
        {
            var targets = MetadataV2ServicePaths.Resolve(snapshot.Graph, new()
            {
                FolderName = serviceLeaf is null ? null : folderName,
                PublicName = serviceLeaf ?? folderName,
                Tenant = TenantScopeHelpers.ResolveRequestTenantId(context)
            });
            var logicalNames = targets.Select(service => service.Metadata.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            entries = projection.Entries.Where(entry => logicalNames.Contains(entry.LogicalName ?? entry.Name)).ToArray();
            if (entries.Length == 0)
            {
                if (logicalNames.Count == 1)
                {
                    var serviceProjection = await BuildServiceDirectoryProjectionAsync(
                        context, graphProvider, rasterStore, licenseStatusProvider, logger,
                        snapshot, serviceName: logicalNames.Single()).ConfigureAwait(false);
                    if (serviceProjection.AccessError is not null)
                    {
                        AppendChallengeIfUnauthorized(context, serviceProjection.AccessStatusCode);
                        return serviceProjection.AccessError;
                    }
                }
                return StandardErrorHelpers.CreateNotFound(context, "Folder or service was not found.");
            }
        }
        return Results.Json(new ServicesDirectoryResponse { Services = entries },
            GeoservicesCatalogJsonContext.Default.ServicesDirectoryResponse, contentType: JsonContentType);
    }

    private static async Task<IResult> HandleGetRestInfo(
        HttpContext context,
        string? f,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions)
    {
        f = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "f", f, context.RequestAborted).ConfigureAwait(false);
        if (!IsSupportedFormat(f))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Output format must be json or pjson.");
        }

        var portalBaseUrl = GeoServicesPortalUrlResolver.GetBaseUrl(context);
        var baseUrl = WithConventionalInstancePath(portalBaseUrl);
        var soapUrl = $"{baseUrl}/services";

        // secureSoapUrl must follow the scheme of the SAME resolved public URL that produced
        // soapUrl, not the internal transport. Behind a TLS-terminating proxy -- the ordinary
        // deployment -- `Public:BaseUrl` is https while `Request.IsHttps` is false, which
        // published the contradictory pair `soapUrl: "https://..."` with `secureSoapUrl: null`
        // and left a client that selects the secure field unable to find the SOAP endpoint.
        var response = new RestInfoResponse
        {
            OwningSystemUrl = portalBaseUrl,
            SoapUrl = soapUrl,
            SecureSoapUrl = IsHttpsBaseUrl(baseUrl, context) ? soapUrl : null,
            AuthInfo = new RestAuthInfo
            {
                IsTokenBasedSecurity = tokenOptions.Value.Enabled,
                TokenServicesUrl = tokenOptions.Value.Enabled
                    ? $"{portalBaseUrl}/sharing/rest/generateToken"
                    : null
            }
        };
        return Results.Json(response, GeoservicesCatalogJsonContext.Default.RestInfoResponse, contentType: JsonContentType);
    }

    private static bool IsHttpsBaseUrl(string baseUrl, HttpContext context)
    {
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var absolute)
            ? string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            : context.Request.IsHttps;
    }

    private static void ThrowIfSoapAccessDenied(ServiceDirectoryProjection projection)
    {
        if (projection.AccessError is not null)
        {
            throw new SoapCatalogAccessException(projection.AccessStatusCode!.Value);
        }
    }

    // The challenge is written only where the access error is actually returned.
    private static void AppendChallengeIfUnauthorized(HttpContext context, int? statusCode)
    {
        if (statusCode == StatusCodes.Status401Unauthorized)
        {
            AccessPolicyHelpers.AppendAuthenticationChallenge(context);
        }
    }
}
