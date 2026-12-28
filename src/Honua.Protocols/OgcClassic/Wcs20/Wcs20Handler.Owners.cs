// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Shared;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using Honua.Infrastructure.Rendering;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    private static async Task<(bool Found, MetadataV2Object? Resource, MetadataV2Service? OwningService)> ResolveResourceForLayerAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        int layerId,
        CancellationToken cancellationToken)
    {
        var matchingBindings = snapshot.Graph.StorageBindings
            .Where(candidate => candidate.StorageLayerId == layerId)
            .ToArray();

        // Storage-layer ids are not unique across stores — the default test graph binds
        // both a feature resource and a raster resource at id 0 — so a coverage route
        // must prefer the raster resource rather than whichever binding happens to come
        // first. Taking the first match would let an unrelated feature service's policy
        // decide a coverage request.
        var routable = matchingBindings
            .Select(binding => snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var candidate)
                && snapshot.IsRoutable(binding, candidate)
                    ? candidate
                    : null)
            .Where(candidate => candidate is not null)
            .Select(candidate => candidate!)
            .ToArray();

        var preferred = routable.FirstOrDefault(candidate => candidate.Type == MetadataV2ObjectType.RasterDataset)
            ?? routable.FirstOrDefault();
        if (preferred is not null)
        {
            var ownerService = await FindOwningCoverageServiceAsync(
                context, snapshot, preferred, cancellationToken).ConfigureAwait(false);
            return ownerService is null ? (false, null, null) : (true, preferred, ownerService);
        }
        if (matchingBindings.Length > 0)
        {
            return (false, null, null);
        }

        // No storage binding. A publication LayerIndex can belong to any protocol, so
        // this fallback must use the same coverage-protocol filter as FindOwningCoverageServiceAsync.
        // Otherwise a FeatureServer publication at the same integer authorizes the WCS
        // route for a key such as read:features/roads.
        var fallbackOwners = snapshot.Graph.Publications
            .Where(publication => publication.LayerIndex == layerId)
            .Select(publication => (
                Publication: publication,
                Resource: snapshot.ResolveResource(publication),
                Service: snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
                    ? service
                    : null))
            .Where(entry => entry.Resource is not null &&
                entry.Service is not null &&
                snapshot.IsRoutable(entry.Publication) &&
                IsCoverageProtocol(entry.Service, entry.Publication) &&
                TenantScopeHelpers.IsPublicationVisible(context, entry.Publication, entry.Resource, entry.Service))
            .Select(entry => (Resource: entry.Resource!, Service: entry.Service!))
            .ToArray();
        if (fallbackOwners.Length > 0)
        {
            var rasterOwners = fallbackOwners
                .Where(entry => entry.Resource.Type == MetadataV2ObjectType.RasterDataset)
                .ToArray();
            var (selectedResource, selectedService) = await SelectCoverageOwnerAsync(
                context,
                rasterOwners.Length > 0 ? rasterOwners : fallbackOwners,
                cancellationToken).ConfigureAwait(false);
            return (true, selectedResource, selectedService);
        }

        return (false, null, null);
    }

    // Only a service that serves coverages can own the request; a resource without one has no coverage to offer.
    private static async Task<MetadataV2Service?> FindOwningCoverageServiceAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        var visible = new List<(MetadataV2Object Resource, MetadataV2Service Service)>();
        foreach (var publication in snapshot.Graph.Publications)
        {
            if (!string.Equals(publication.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) &&
                IsCoverageProtocol(service, publication) &&
                snapshot.IsRoutable(publication) &&
                TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
            {
                visible.Add((resource, service));
            }
        }

        if (visible.Count == 0)
        {
            return null;
        }

        var (_, owningService) = await SelectCoverageOwnerAsync(context, visible, cancellationToken).ConfigureAwait(false);
        return owningService;
    }

    private static async Task<(MetadataV2Object Resource, MetadataV2Service Service)> SelectCoverageOwnerAsync(
        HttpContext context,
        IReadOnlyList<(MetadataV2Object Resource, MetadataV2Service Service)> visible,
        CancellationToken cancellationToken)
    {
        (MetadataV2Object Resource, MetadataV2Service Service)? policyBearing = null;
        (MetadataV2Object Resource, MetadataV2Service Service)? grantMatch = null;
        var scopeGoverned = LayerScopedWriteKey.IsScopeGovernedPrincipal(context.User);
        foreach (var candidate in visible)
        {
            if (candidate.Service.AccessPolicy is not null)
            {
                policyBearing ??= candidate;
            }

            if (scopeGoverned && grantMatch is null)
            {
                var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
                    context, candidate.Resource, candidate.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false);
                if (decision.IsAllowed)
                {
                    grantMatch = candidate;
                }
            }
        }

        return grantMatch ?? policyBearing ?? visible[0];
    }

    private static bool IsCoverageProtocol(MetadataV2Service service, MetadataV2Layer publication)
        => ServiceProtocols.IsProtocolEnabled(service, publication, WcsProtocolName);

    private static MetadataV2Service? FindServiceForProtocol(
        MetadataV2GraphSnapshot snapshot,
        string serviceName,
        string protocol)
        => snapshot.Graph.Services.FirstOrDefault(candidate =>
            string.Equals(candidate.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase)
            && candidate.IsRoutable()
            && ServiceProtocols.IsProtocolEnabled(candidate, protocol));

    private async Task<RasterInfo?> GetPrimaryRasterWithExtentAsync(int layerId, WcsRasterMetadata metadata, CancellationToken cancellationToken)
    {
        var raster = await _coverageBackend.GetPrimaryRasterInfoAsync(layerId, metadata, cancellationToken).ConfigureAwait(false);
        if (raster is null)
        {
            return null;
        }

        if (raster.Value.Extent is null)
        {
            var extent = await _coverageBackend.GetExtentAsync(layerId, raster.Value.Id, cancellationToken).ConfigureAwait(false);
            if (extent.HasValue)
            {
                raster = raster.Value with { Extent = extent };
            }
        }

        return raster;
    }

    private static int? GetNativeSrid(WcsCoverage coverage)
    {
        var srid = coverage.Raster.Extent?.Srid ?? coverage.Raster.Srid;
        return srid is > 0 ? srid : null;
    }

    private async Task<WcsSupportedCrs> ResolveSupportedCrsAsync(
        IEnumerable<int?> nativeSrids,
        CancellationToken cancellationToken)
    {
        var seeds = new List<int>();
        void AddSeed(int? candidate)
        {
            if (candidate is > 0 && !seeds.Contains(candidate.Value))
            {
                seeds.Add(candidate.Value);
            }
        }

        foreach (var nativeSrid in nativeSrids)
        {
            AddSeed(nativeSrid);
        }

        foreach (var defaultSrid in Wcs20Utilities.DefaultCrsIdentifiers)
        {
            AddSeed(defaultSrid);
        }

        var srids = new HashSet<int>();
        var uris = new List<string>();
        foreach (var seed in seeds)
        {
            switch (await _crsRegistry.IsSridSupportedAsync(seed, cancellationToken).ConfigureAwait(false))
            {
                case true:
                    srids.Add(seed);
                    uris.Add(CreateCrsUri(seed));
                    break;
            }
        }

        return new WcsSupportedCrs(srids, uris);
    }

    private static IResult? ValidateCommonParameters(HttpContext context)
    {
        var isLegacy = Wcs20Utilities.IsVersion10(
            GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Version),
            GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.AcceptVersions));
        var service = GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Service);
        if (!string.IsNullOrWhiteSpace(service) &&
            !string.Equals(service, Wcs20Utilities.ServiceType, StringComparison.OrdinalIgnoreCase))
        {
            return isLegacy
                ? Wcs10ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                    "SERVICE must be WCS when supplied.",
                    Wcs20Utilities.Parameters.Service)
                : Wcs20ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                    "SERVICE must be WCS when supplied.",
                    Wcs20Utilities.Parameters.Service);
        }

        var version = GetQueryValue(context.Request.Query, Wcs20Utilities.Parameters.Version);
        if (!string.IsNullOrWhiteSpace(version) &&
            !OgcParameterValidator.TryParseVersion(version, Wcs20Utilities.SupportedVersions, out _, out _))
        {
            return isLegacy
                ? Wcs10ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
                    $"Unsupported version '{version}'. This service supports WCS {Wcs20Utilities.Version} and {Wcs20Utilities.Version10}.",
                    Wcs20Utilities.Parameters.Version)
                : Wcs20ErrorResults.CreateBadRequest(
                    Wcs20Utilities.ExceptionCodes.VersionNegotiationFailed,
                    $"Unsupported version '{version}'. This service supports WCS {Wcs20Utilities.Version} and {Wcs20Utilities.Version10}.",
                    Wcs20Utilities.Parameters.Version);
        }

        return null;
    }

    internal static string ResolveTelemetryOperation(string operation)
        => RequestTelemetryClassifier.ResolveBoundedOgcOperation("wcs", operation);

    internal static IResult? ValidateGetCoverageParameters(IQueryCollection query)
    {
        foreach (var parameter in query.Keys)
        {
            if (_getCoverageAllowedParameters.Contains(parameter))
            {
                continue;
            }

            if (_explicitlyUnsupportedGetCoverageParameters.Contains(parameter))
            {
                return Wcs20ErrorResults.CreateNotImplemented(
                    Wcs20Utilities.ExceptionCodes.OperationNotSupported,
                    $"{parameter} is not supported by this WCS GetCoverage implementation.",
                    parameter);
            }

            return Wcs20ErrorResults.CreateBadRequest(
                Wcs20Utilities.ExceptionCodes.InvalidParameterValue,
                $"Unsupported GetCoverage parameter '{parameter}'.",
                parameter);
        }

        return null;
    }

    private static IResult CreateAccessDeniedResult(HttpContext context, AccessDecision decision)
    {
        ResponseAccessVerdict.Record(context, decision);
        if (decision.RequiresAuthentication)
        {
            AccessPolicyHelpers.AppendAuthenticationChallenge(context);
            return Wcs20ErrorResults.CreateUnauthorized(AccessPolicyHelpers.AuthRequiredMessage);
        }

        return Wcs20ErrorResults.CreateForbidden(AccessPolicyHelpers.AccessForbiddenMessage);
    }


    private readonly record struct CoverageListResult(IReadOnlyList<WcsCoverage> Coverages, IResult? Error, MetadataV2ObjectMetadata? Metadata = null);

    private readonly record struct CoverageResolutionResult(WcsCoverage? Coverage, IResult? Error);

    private readonly record struct LayerCoverageResult(WcsCoverage? Coverage, IResult? Error);

    private readonly record struct ServiceResolutionResult(MetadataV2Service? Service, IResult? Error);

    private readonly record struct WcsCoverage(
        MetadataV2Object Resource,
        int LayerId,
        RasterInfo Raster,
        MetadataV2Service? Service,
        int? PublicationLayerIndex = null)
    {
        public required DescriptiveMetadata Descriptive { get; init; }
    }

    private readonly record struct WcsCoverageIdentifier(string Raw, int? LayerId);

    internal readonly record struct WcsParameterError(string ExceptionCode, string Detail, string Locator);

    private readonly record struct WcsSupportedCrs(IReadOnlySet<int> Srids, IReadOnlyList<string> Uris);
}
