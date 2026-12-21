// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

using Honua.Infrastructure.SharedCaching;

namespace Honua.Infrastructure.Validation;

internal static partial class LayerValidationHelpers
{
    internal static Func<HttpContext, string, string, int, IResult>? ODataErrorFactoryOverride { get; set; }

    internal static Func<HttpContext, CancellationToken>? ODataCancellationTokenResolverOverride { get; set; }
    internal enum ValidationProtocol
    {
        OData,
        OgcFeatures,

        // A tile route must not use the path-classified GeoServices formatter, which would wrap its error as HTTP 200.
        ProblemJson
    }

    internal readonly record struct MetadataV2ValidationResult(
        bool IsValid,
        MetadataV2Layer? Publication,
        MetadataV2Object? Resource,
        MetadataV2Service? Service,
        IResult? ErrorResult,
        MetadataV2GraphSnapshot? Snapshot = null)
    {
        // Null unless the layer resolved through a publication of a service in a snapshot.
        public MetadataV2ServiceLayerTriple? ToServiceLayer()
            => this is { Service: { } service, Publication: { } publication, Resource: { } resource, Snapshot: { } snapshot }
                ? new MetadataV2ServiceLayerTriple(service, publication, resource).BoundTo(snapshot)
                : null;
    }

    private static IResult CreateODataError(HttpContext context, string message, int statusCode)
    {
        var errorCode = statusCode switch
        {
            400 => "InvalidRequest",
            404 => "ResourceNotFound",
            409 => "AmbiguousIdentifier",
            _ => "Error"
        };

        var factory = ODataErrorFactoryOverride;
        if (factory is null)
        {
            return statusCode == StatusCodes.Status409Conflict
                ? StandardErrorHelpers.CreateConflict(context, message)
                : StandardErrorHelpers.CreateNotFound(context, message);
        }
        return factory(context, errorCode, message, statusCode);
    }

    private static IResult CreateOgcError(HttpContext context, string message, int statusCode)
    {
        return statusCode switch
        {
            400 => StandardErrorHelpers.CreateBadRequest(context, message),
            404 => StandardErrorHelpers.CreateNotFound(context, message),
            409 => StandardErrorHelpers.CreateConflict(context, message),
            _ => StandardErrorHelpers.CreateInternalServerError(context, message)
        };
    }

    private static IResult CreateProblemJsonError(HttpContext context, string message, int statusCode)
    {
        var title = statusCode switch
        {
            StatusCodes.Status400BadRequest => "Bad Request",
            StatusCodes.Status401Unauthorized => "Unauthorized",
            StatusCodes.Status403Forbidden => "Forbidden",
            StatusCodes.Status404NotFound => "Not Found",
            StatusCodes.Status409Conflict => "Conflict",
            _ => "Error"
        };
        return ProblemDetailsHelpers.CreateProblem(context, "about:blank", statusCode, title, message);
    }

    private static async Task<IResult?> RequireResourceAccessAsProblemJsonAsync(
        HttpContext context,
        MetadataV2Object resource,
        MetadataV2Service? service,
        AuthorizationOperation operation,
        CancellationToken cancellationToken)
    {
        // honua-allow: HN0006b Shared ProblemJson access-policy wrapper; callers enforce field-mask policy.
        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            context,
            resource,
            service,
            operation,
            cancellationToken).ConfigureAwait(false);
        if (decision.IsAllowed)
        {
            return null;
        }

        return decision.RequiresAuthentication
            ? CreateProblemJsonError(context, AccessPolicyHelpers.AuthRequiredMessage, StatusCodes.Status401Unauthorized)
            : CreateProblemJsonError(context, AccessPolicyHelpers.AccessForbiddenMessage, StatusCodes.Status403Forbidden);
    }

    // ---- Metadata v2 validation. Resolves a (publication, resource, service) triple
    // from the V2 graph snapshot for the given layer id (or collection id) and applies
    // the same access-policy + protocol-enablement checks as the v1 methods above.

    public static Task<MetadataV2ValidationResult> ValidateLayerWithAccessV2Async(
        HttpContext context,
        int layerId,
        ValidationProtocol protocol,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
        => ValidateLayerWithAccessV2CoreAsync(
            context,
            layerId,
            protocol,
            scope,
            requiredProtocol,
            operation: null,
            cancellationToken);

    private static async Task<MetadataV2ValidationResult> ValidateLayerWithAccessV2CoreAsync(
        HttpContext context,
        int layerId,
        ValidationProtocol protocol,
        AccessScope scope,
        string? requiredProtocol,
        AuthorizationOperation? operation,
        CancellationToken cancellationToken)
    {
        var effectiveToken = protocol == ValidationProtocol.OData && ODataCancellationTokenResolverOverride is not null
            ? ODataCancellationTokenResolverOverride(context)
            : cancellationToken;

        var snapshot = await GetV2SnapshotAsync(context, effectiveToken).ConfigureAwait(false);
        var resolvedOperation = operation ?? AccessPolicyHelpers.DefaultOperationForScope(scope);
        var (publication, resource, service, ambiguityError) = await ResolveV2TripleAsync(
            context, (snapshot, layerId, requiredProtocol, resolvedOperation), effectiveToken).ConfigureAwait(false);
        if (TryCreateAmbiguousLayerResult(context, ambiguityError, protocol) is { } ambiguousResult)
        {
            return ambiguousResult;
        }

        if (publication is null || !snapshot.IsRoutable(publication))
        {
            if (ChallengeTenantHiddenLayer(context, snapshot, layerId, requiredProtocol, protocol) is { } challenge)
            {
                return new MetadataV2ValidationResult(false, null, null, null, challenge);
            }

            var msg = $"Layer {layerId} not found";
            return new MetadataV2ValidationResult(
                false,
                null,
                null,
                null,
                CreateProtocolError(context, protocol, (msg, StatusCodes.Status404NotFound)));
        }

        // Per-operation RBAC grants are consulted first via the shared seam; the coarse
        // AccessPolicy is the no-grant fallback. This central validator is the enforcement
        // point for OData / OGC API Features / WFS / tiles / STAC layer reads & mutations,
        // so wiring it here re-routes those adapters through the resolver consistently.
        // /tiles' ProblemJson opt-in must also govern authorization failures, not just
        // not-found: AccessPolicyHelpers.RequireResourceAccessAsync formats denials via
        // StandardErrorHelpers, which the path-classified StandardErrorResponseFormatter
        // would otherwise wrap as a GeoServices 200-envelope for /tiles. Evaluate the
        // decision directly and format it as problem+json here.
        var accessError = protocol == ValidationProtocol.ProblemJson
            ? await RequireResourceAccessAsProblemJsonAsync(context, resource!, service, resolvedOperation, effectiveToken).ConfigureAwait(false)
            : await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource!, resolvedOperation, service, effectiveToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return new MetadataV2ValidationResult(false, publication, resource, service, accessError);
        }

        if (!string.IsNullOrWhiteSpace(requiredProtocol) && service is not null &&
            !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, requiredProtocol))
        {
            var msg = MetadataV2ServiceProtocols.IsProtocolEnabled(service, requiredProtocol)
                ? $"{requiredProtocol} is not enabled for this layer."
                : $"{requiredProtocol} is not enabled for this service.";
            var error = protocol switch
            {
                ValidationProtocol.OData => CreateODataError(context, msg, StatusCodes.Status404NotFound),
                ValidationProtocol.OgcFeatures => CreateOgcError(context, msg, StatusCodes.Status404NotFound),
                ValidationProtocol.ProblemJson => CreateProblemJsonError(context, msg, StatusCodes.Status404NotFound),
                _ => StandardErrorHelpers.CreateNotFound(context, msg),
            };
            return new MetadataV2ValidationResult(false, publication, resource, service, error);
        }

        ValidatedMetadataSnapshot.Remember(context, resource!, snapshot);
        SharedCacheResponse.UsePublication(context, service, publication);
        return new MetadataV2ValidationResult(true, publication, resource, service, null, snapshot);
    }

    // An unauthenticated request for a layer another tenant owns is a challenge rather than 404, so the client can tell that authenticating would help; an authenticated other-tenant principal still gets concealment.
    private static IResult? ChallengeTenantHiddenLayer(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        int layerId,
        string? requiredProtocol,
        ValidationProtocol? protocol)
    {
        if (context.User?.Identity?.IsAuthenticated == true)
        {
            return null;
        }

        // Challenge only what authenticating could open. Resolution falls back to a publication
        // whose service does not serve the requested protocol, and its own tenant would still
        // get 404 there, so that layer stays 404 and its existence is not disclosed.
        var (hidden, _, hiddenService, _) = ResolveV2TripleForTenant(snapshot, layerId, requiredProtocol, tenantId: null, applyTenantScope: false);
        if (hidden is null
            || (!string.IsNullOrWhiteSpace(requiredProtocol) && hiddenService is not null
                && !MetadataV2ServiceProtocols.IsProtocolEnabled(hiddenService, requiredProtocol)))
        {
            return null;
        }

        if (protocol == ValidationProtocol.ProblemJson)
        {
            AccessPolicyHelpers.AppendAuthenticationChallenge(context);
            return CreateProblemJsonError(context, AccessPolicyHelpers.AuthRequiredMessage, StatusCodes.Status401Unauthorized);
        }

        return ChallengeTenantHiddenPublication(context, hidden);
    }

    public static Task<MetadataV2ValidationResult> ValidateLayerWithAccessV2Async(
        HttpContext context,
        int layerId,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
        => ValidateLayerWithAccessV2Async(context, layerId, AccessPolicyHelpers.DefaultOperationForScope(scope),
            scope, requiredProtocol, cancellationToken);

    public static async Task<MetadataV2ValidationResult> ValidateLayerWithAccessV2Async(
        HttpContext context,
        int layerId,
        AuthorizationOperation operation,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        var (publication, resource, service, ambiguityError) = await ResolveV2TripleAsync(
            context, (snapshot, layerId, requiredProtocol, operation), cancellationToken).ConfigureAwait(false);
        if (TryCreateAmbiguousLayerResult(context, ambiguityError) is { } ambiguousResult) return ambiguousResult;

        if (publication is null || !snapshot.IsRoutable(publication))
        {
            var error = ChallengeTenantHiddenLayer(context, snapshot, layerId, requiredProtocol, protocol: null)
                ?? StandardErrorHelpers.CreateNotFound(context, $"Layer {layerId} not found");
            return new MetadataV2ValidationResult(false, null, null, null, error);
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource!, operation, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null) return new MetadataV2ValidationResult(false, publication, resource, service, accessError);

        if (!string.IsNullOrWhiteSpace(requiredProtocol) && service is not null &&
            !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, requiredProtocol))
        {
            var msg = MetadataV2ServiceProtocols.IsProtocolEnabled(service, requiredProtocol)
                ? $"{requiredProtocol} is not enabled for this layer."
                : $"{requiredProtocol} is not enabled for this service.";
            return new MetadataV2ValidationResult(false, publication, resource, service,
                StandardErrorHelpers.CreateNotFound(context, msg));
        }

        ValidatedMetadataSnapshot.Remember(context, resource!, snapshot);
        SharedCacheResponse.UsePublication(context, service, publication);
        return new MetadataV2ValidationResult(true, publication, resource, service, null, snapshot);
    }

    public static Task<MetadataV2ValidationResult> ValidateCollectionWithAccessV2Async(
        HttpContext context,
        string collectionId,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = MetadataV2ServiceProtocols.OgcFeatures,
        bool preferExactPublicationId = false,
        bool preferAdvertisedCollectionId = false,
        CancellationToken cancellationToken = default)
        => ValidateCollectionWithAccessV2CoreAsync(
            context,
            collectionId,
            false,
            scope,
            requiredProtocol,
            preferExactPublicationId: preferExactPublicationId,
            preferAdvertisedCollectionId: preferAdvertisedCollectionId,
            cancellationToken: cancellationToken);

    public static Task<MetadataV2ValidationResult> ValidateCollectionWithAccessV2Async(
        HttpContext context,
        string collectionId,
        MetadataV2GraphSnapshot snapshot,
        bool preferExactPublicationId = false,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = MetadataV2ServiceProtocols.OgcFeatures,
        bool preferAdvertisedCollectionId = false,
        CancellationToken cancellationToken = default)
        => ValidateCollectionWithAccessV2CoreAsync(
            context,
            collectionId,
            false,
            scope,
            requiredProtocol,
            snapshot,
            preferExactPublicationId,
            preferAdvertisedCollectionId,
            cancellationToken: cancellationToken);

    public static Task<MetadataV2ValidationResult> ValidateStorageCollectionWithAccessV2Async(
        HttpContext context,
        string collectionId,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
        => ValidateCollectionWithAccessV2CoreAsync(
            context, collectionId, true, scope, requiredProtocol, cancellationToken: cancellationToken);

    internal static string? AdvertisedCollectionId(MetadataV2Layer publication, MetadataV2Object? resource)
    {
        var collectionId = publication.ServiceLocalId ?? publication.Path ?? resource?.Metadata.Name;
        return string.IsNullOrWhiteSpace(collectionId) ? resource?.Metadata.Id : collectionId;
    }

    internal static string? AdvertisedCollectionId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object? resource)
    {
        var localId = publication.ServiceLocalId;
        if (!string.IsNullOrWhiteSpace(localId))
        {
            // Numeric service-local IDs are per-service GeoServices layer indexes; on unscoped
            // OGC collection catalogs advertise the globally unique storage layer id instead.
            if (int.TryParse(localId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                && snapshot.ResolveStorageLayerId(publication, resource) is int storageLayerId)
            {
                return storageLayerId.ToString(CultureInfo.InvariantCulture);
            }

            return localId;
        }

        var fallback = publication.Path ?? resource?.Metadata.Name;
        return string.IsNullOrWhiteSpace(fallback) ? resource?.Metadata.Id : fallback;
    }

    internal static MetadataV2Layer? SelectMatchingCollectionPublication(
        IEnumerable<MetadataV2Layer> publications,
        Func<MetadataV2Layer, bool> matches,
        Func<MetadataV2Layer, bool> isTenantVisible,
        Func<MetadataV2Layer, bool> isProtocolEnabled,
        Func<MetadataV2Layer, bool> isPreferredType)
    {
        ArgumentNullException.ThrowIfNull(publications);
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(isTenantVisible);
        ArgumentNullException.ThrowIfNull(isProtocolEnabled);
        ArgumentNullException.ThrowIfNull(isPreferredType);

        MetadataV2Layer? firstVisible = null;
        MetadataV2Layer? bestEnabled = null;
        var bestRank = int.MinValue;
        foreach (var publication in publications)
        {
            if (!matches(publication) || !isTenantVisible(publication))
            {
                continue;
            }

            firstVisible ??= publication;
            if (!isProtocolEnabled(publication))
            {
                continue;
            }

            var rank = (isPreferredType(publication) ? 2 : 0) + (publication.IsPrimary ? 1 : 0);
            if (bestEnabled is null || rank > bestRank)
            {
                bestEnabled = publication;
                bestRank = rank;
            }
        }

        return bestEnabled ?? firstVisible;
    }

    private static bool MatchesCollectionCandidate(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string collectionId)
    {
        if (int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericCollectionId) &&
            snapshot.ResolveStorageLayerId(publication) is int boundStorageLayerId &&
            boundStorageLayerId != numericCollectionId)
        {
            return false;
        }

        if (string.Equals(publication.ServiceLocalId, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Path, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Title, collectionId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(publication.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var resource = snapshot.ResolveResource(publication);
        return resource is not null &&
            (string.Equals(resource.Metadata.Name, collectionId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(resource.Metadata.Title, collectionId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(resource.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<MetadataV2ValidationResult> ValidateCollectionWithAccessV2CoreAsync(
        HttpContext context,
        string collectionId,
        bool resolveByStorageLayerId,
        AccessScope scope = AccessScope.Read,
        string? requiredProtocol = MetadataV2ServiceProtocols.OgcFeatures,
        MetadataV2GraphSnapshot? snapshot = null,
        bool preferExactPublicationId = false,
        bool preferAdvertisedCollectionId = false,
        AuthorizationOperation? operation = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collectionId))
        {
            return new MetadataV2ValidationResult(
                false,
                null,
                null,
                null,
                StandardErrorHelpers.CreateBadRequest(context, "Collection id is required."));
        }

        snapshot ??= await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        var resolvedOperation = operation ?? AccessPolicyHelpers.DefaultOperationForScope(scope);

        if (resolveByStorageLayerId &&
            int.TryParse(collectionId, NumberStyles.None, CultureInfo.InvariantCulture, out var storageLayerId))
        {
            var collections = await ResolveStorageCollectionsWithAccessV2Async(
                snapshot,
                new StorageCollectionAccess(new(context, resolvedOperation, cancellationToken))
                {
                    RequiredProtocol = requiredProtocol,
                    StorageLayerId = storageLayerId,
                }).ConfigureAwait(false);
            return collections.TryGetValue(storageLayerId, out var collection)
                ? collection
                : new MetadataV2ValidationResult(false, null, null, null,
                    StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found."));
        }

        bool MatchesCollectionId(MetadataV2Layer p)
            => MatchesCollectionCandidate(snapshot, p, collectionId);

        MetadataV2Layer? publication = null;

        // When a protocol is specified, prefer the matching publication so a STAC
        // collection request that shares a serviceLocalId with another protocol's
        // publication (e.g. a GSR Feature Service publication with the same local id)
        // doesn't get dispatched to the wrong protocol. Among protocol-enabled candidates,
        // prefer the one whose publication type is the canonical surface for the protocol
        // (e.g. an ogc-collection for OGC API Features); a single layer index is commonly
        // published through several surfaces (feature, map, image, OGC, STAC) and every
        // service enables every protocol, so without the publication-type preference the
        // first publication in document order wins — which routes feature reads to the
        // raster image binding and 500s.
        bool IsTenantVisible(MetadataV2Layer p)
        {
            var matchedResource = snapshot.ResolveResource(p);
            var matchedService = snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var s) ? s : null;
            return snapshot.IsRoutable(p) &&
                TenantScopeHelpers.IsPublicationVisible(context, p, matchedResource, matchedService);
        }

        var (numericPublication, numericAmbiguity) = await TryResolveNumericCollectionAsync(
            context,
            (snapshot, collectionId, requiredProtocol, IsTenantVisible, resolvedOperation),
            cancellationToken).ConfigureAwait(false);
        if (TryCreateAmbiguousLayerResult(context, numericAmbiguity) is { } ambiguousResult) return ambiguousResult;
        publication = numericPublication;

        // The id written into a Features or Tiles collection document
        // (service-local id, else path, else resource name) must bind that publication
        // even when another publication's title or name reuses it. A visible advertised
        // match does not fall through to an alias. Maps does not set this flag.
        if (publication is null && preferAdvertisedCollectionId)
        {
            publication = SelectMatchingCollectionPublication(
                snapshot.Graph.Publications,
                publication => string.Equals(
                    AdvertisedCollectionId(snapshot, publication, snapshot.ResolveResource(publication)),
                    collectionId,
                    StringComparison.OrdinalIgnoreCase),
                IsTenantVisible,
                publication => string.IsNullOrWhiteSpace(requiredProtocol) ||
                    (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var serviceForProtocol) &&
                     MetadataV2ServiceProtocols.IsProtocolEnabled(serviceForProtocol, requiredProtocol)),
                publication => !string.IsNullOrWhiteSpace(requiredProtocol) &&
                    MetadataV2ServiceProtocols.IsPreferredPublicationType(requiredProtocol, publication.PublicationType));
        }

        // Stable IDs must remain addressable even when another publication's display
        // alias matches the ID. Access and protocol checks below still apply to the
        // exact publication; a denied exact ID must never fall through to an alias.
        if (publication is null && preferExactPublicationId)
        {
            publication = snapshot.Graph.Publications.FirstOrDefault(p =>
                string.Equals(p.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase) && IsTenantVisible(p));
        }

        if (publication is null && !string.IsNullOrWhiteSpace(requiredProtocol))
        {
            var protocolMatches = snapshot.Graph.Publications.Where(p =>
                MatchesCollectionId(p) &&
                IsTenantVisible(p) &&
                snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var s) &&
                MetadataV2ServiceProtocols.IsProtocolEnabled(s, requiredProtocol));
            publication = protocolMatches
                .OrderByDescending(p => MetadataV2ServiceProtocols.IsPreferredPublicationType(requiredProtocol, p.PublicationType))
                .ThenByDescending(p => p.IsPrimary)
                .FirstOrDefault();
        }
        publication ??= snapshot.Graph.Publications.FirstOrDefault(p => MatchesCollectionId(p) && IsTenantVisible(p));

        if (publication is null || !snapshot.IsRoutable(publication))
        {
            return new MetadataV2ValidationResult(
                false,
                null,
                null,
                null,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found."));
        }

        var resource = snapshot.ResolveResource(publication);
        var service = snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var resolvedService)
            ? resolvedService
            : null;

        if (!TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
        {
            return new MetadataV2ValidationResult(
                false,
                null,
                null,
                null,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found."));
        }

        if (!snapshot.IsRoutable(publication))
        {
            return new MetadataV2ValidationResult(
                false,
                publication,
                null,
                service,
                StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found."));
        }

        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource!, resolvedOperation, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return new MetadataV2ValidationResult(false, publication, resource, service, accessError);
        }

        if (!string.IsNullOrWhiteSpace(requiredProtocol) && service is not null &&
            !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, requiredProtocol))
        {
            var msg = MetadataV2ServiceProtocols.IsProtocolEnabled(service, requiredProtocol)
                ? $"{requiredProtocol} is not enabled for this layer."
                : $"{requiredProtocol} is not enabled for this service.";
            var error = StandardErrorHelpers.CreateNotFound(context, msg);
            return new MetadataV2ValidationResult(false, publication, resource, service, error);
        }

        ValidatedMetadataSnapshot.Remember(context, resource!, snapshot);
        SharedCacheResponse.UsePublication(context, service, publication);
        return new MetadataV2ValidationResult(true, publication, resource, service, null, snapshot);
    }

    public sealed record StorageCollectionOptions(
        string? RequiredProtocol,
        AccessScope Scope = AccessScope.Read,
        CancellationToken CancellationToken = default)
    {
        public int? StorageLayerId { get; init; }
    }

    public static async Task<IReadOnlyDictionary<int, MetadataV2ValidationResult>> ResolveStorageCollectionsWithAccessV2Async(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        StorageCollectionOptions options)
        => await ResolveStorageCollectionsWithAccessV2Async(snapshot,
            new StorageCollectionAccess(new(context, AccessPolicyHelpers.DefaultOperationForScope(options.Scope), options.CancellationToken))
            {
                RequiredProtocol = options.RequiredProtocol,
                StorageLayerId = options.StorageLayerId,
            }).ConfigureAwait(false);

    private static async Task<IReadOnlyDictionary<int, MetadataV2ValidationResult>> ResolveStorageCollectionsWithAccessV2Async(
        MetadataV2GraphSnapshot snapshot,
        StorageCollectionAccess request)
    {
        var collections = new Dictionary<int, (MetadataV2ValidationResult Result, AccessDecision Decision)>();
        foreach (var publication in snapshot.Graph.Publications)
        {
            request.Access.CancellationToken.ThrowIfCancellationRequested();
            var id = snapshot.ResolveStorageLayerId(publication);
            if (!id.HasValue || (request.StorageLayerId.HasValue && id.Value != request.StorageLayerId.Value)
                || (request.ResourceId is not null && publication.ResourceId != request.ResourceId))
            {
                continue;
            }
            var service = ResolveVisibleProtocolService(request.Access.Context, snapshot, publication, request.RequiredProtocol);
            if (service is null)
            {
                continue;
            }
            var resource = snapshot.ResolveResource(publication)!;
            var (candidate, decision) = await EvaluateStoragePublicationAccessAsync(
                request.Access,
                new(true, publication, resource, service, null, snapshot)).ConfigureAwait(false);
            if (!collections.TryGetValue(id.Value, out var existing) ||
                (candidate.IsValid && !existing.Result.IsValid) ||
                (candidate.IsValid == existing.Result.IsValid && publication.IsPrimary && !existing.Result.Publication!.IsPrimary))
            {
                collections[id.Value] = (candidate, decision);
            }
        }

        return FinalizeStorageCollectionResults(request, collections);
    }

    private static async Task<(MetadataV2ValidationResult Result, AccessDecision Decision)> EvaluateStoragePublicationAccessAsync(
        ResourceAccessContext access,
        MetadataV2ValidationResult candidate)
    {
        var resource = candidate.Resource!;
        // honua-allow: HN0006b Shared storage access-policy helper; callers enforce field-mask policy or serve raster coverages.
        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            access.Context, resource, candidate.Service, access.Operation, access.CancellationToken).ConfigureAwait(false);
        if (decision.IsAllowed)
        {
            ValidatedMetadataSnapshot.Remember(access.Context, resource, candidate.Snapshot!);
        }
        return (candidate with { IsValid = decision.IsAllowed, ErrorResult = null }, decision);
    }

    private static Dictionary<int, MetadataV2ValidationResult> FinalizeStorageCollectionResults(
        StorageCollectionAccess request,
        Dictionary<int, (MetadataV2ValidationResult Result, AccessDecision Decision)> collections)
    {
        // Listing callers (!StorageLayerId.HasValue) filter denied entries out of a 200 OK response,
        // so they must not call CreateAccessDeniedResult (which writes WWW-Authenticate and Restricted).
        if (!request.StorageLayerId.HasValue)
        {
            return collections.ToDictionary(static entry => entry.Key, static entry => entry.Value.Result);
        }

        var results = new Dictionary<int, MetadataV2ValidationResult>(collections.Count);
        foreach (var (id, (result, decision)) in collections)
        {
            var errorResult = AccessPolicyHelpers.CreateAccessDeniedResult(request.Access.Context, decision);
            results[id] = result with { IsValid = errorResult is null, ErrorResult = errorResult };
        }

        return results;
    }

    internal readonly record struct LayerReadAccessResult(
        bool NotFound,
        AccessDecision Decision,
        MetadataV2Object? Resource,
        MetadataV2Service? Service);

    public static async Task<LayerReadAccessResult> EvaluateLayerReadAccessV2Async(
        HttpContext context,
        int layerId,
        string? requiredProtocol = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        var (publication, resource, service, _) = await ResolveV2TripleAsync(
            context, (snapshot, layerId, requiredProtocol, AuthorizationOperation.Query), cancellationToken).ConfigureAwait(false);

        if (publication is null || !snapshot.IsRoutable(publication))
        {
            return new LayerReadAccessResult(NotFound: true, default, null, null);
        }

        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            context,
            resource!,
            service,
            AccessPolicyHelpers.DefaultOperationForScope(AccessScope.Read),
            cancellationToken).ConfigureAwait(false);

        var callerResource = decision.IsAllowed
            ? await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                context,
                resource!,
                cancellationToken).ConfigureAwait(false)
            : resource;
        if (decision.IsAllowed && callerResource is null)
        {
            decision = AccessDecision.Forbidden(AccessPolicyHelpers.AccessForbiddenMessage);
        }

        return new LayerReadAccessResult(NotFound: false, decision, callerResource, service);
    }

    public static IReadOnlyDictionary<int, MetadataV2Service> BuildPrimaryServiceMapV2(
        MetadataV2GraphSnapshot snapshot,
        string? requiredProtocol = null,
        IEnumerable<MetadataV2Layer>? publications = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // Track the chosen publication alongside the service so subsequent tie-break
        // decisions can consult publication.IsPrimary.
        var byLayer = new Dictionary<int, (MetadataV2Layer Publication, MetadataV2Service Service)>();
        foreach (var pub in publications ?? snapshot.Graph.Publications)
        {
            if (!pub.LayerIndex.HasValue || !snapshot.IsRoutable(pub))
            {
                continue;
            }
            if (!snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var service))
            {
                continue;
            }
            if (!byLayer.TryGetValue(pub.LayerIndex.Value, out var existing))
            {
                byLayer[pub.LayerIndex.Value] = (pub, service);
                continue;
            }

            // Tie-break:
            //   1. requiredProtocol match
            //   2. publication.IsPrimary
            //   3. lexicographically earliest service name
            var hasProtocolGate = !string.IsNullOrWhiteSpace(requiredProtocol);
            var existingMatches = hasProtocolGate && MetadataV2ServiceProtocols.IsProtocolEnabled(existing.Service, existing.Publication, requiredProtocol!);
            var candidateMatches = hasProtocolGate && MetadataV2ServiceProtocols.IsProtocolEnabled(service, pub, requiredProtocol!);
            if (candidateMatches && !existingMatches)
            {
                byLayer[pub.LayerIndex.Value] = (pub, service);
                continue;
            }
            if (existingMatches != candidateMatches)
            {
                continue;
            }

            if (pub.IsPrimary && !existing.Publication.IsPrimary)
            {
                byLayer[pub.LayerIndex.Value] = (pub, service);
                continue;
            }
            if (existing.Publication.IsPrimary != pub.IsPrimary)
            {
                continue;
            }

            if (string.Compare(service.Metadata.Name, existing.Service.Metadata.Name, StringComparison.OrdinalIgnoreCase) < 0)
            {
                byLayer[pub.LayerIndex.Value] = (pub, service);
            }
        }
        return byLayer.ToDictionary(kv => kv.Key, kv => kv.Value.Service);
    }

    public static async Task<string?> ResolvePrimaryServiceNameByProtocolV2Async(
        HttpContext context,
        int layerId,
        string? requiredProtocol,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        return ResolveVisibleProtocolCandidates(context, snapshot, (layerId, requiredProtocol))
            .OrderByDescending(candidate =>
                MetadataV2ServiceProtocols.IsPreferredPublicationType(
                    requiredProtocol,
                    candidate.Publication.PublicationType))
            .ThenBy(candidate => candidate.Service.Metadata.Name, StringComparer.OrdinalIgnoreCase)
            .Select(candidate => candidate.Service.Metadata.Name)
            .FirstOrDefault();
    }

    private static MetadataV2Service? ResolveVisibleProtocolService(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string? requiredProtocol)
    {
        if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
        {
            return null;
        }

        var resource = snapshot.ResolveResource(publication);
        if (!snapshot.IsRoutable(publication) ||
            !TenantScopeHelpers.IsPublicationVisible(context, publication, resource, service))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(requiredProtocol) ||
               MetadataV2ServiceProtocols.IsProtocolEnabled(service, requiredProtocol)
            ? service
            : null;
    }

    // A retired publication is missing, so a disabled layer answers 404 instead of being served.
    internal static bool IsRetired(MetadataV2Object resource)
        => resource.Status.Lifecycle == MetadataV2LifecycleStatus.Retired;

    private static async Task<MetadataV2GraphSnapshot> GetV2SnapshotAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var provider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        return await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }

    private static (MetadataV2Layer? Publication, MetadataV2Object? Resource, MetadataV2Service? Service, string? AmbiguityError)
        SelectTripleFromCandidates(
            MetadataV2GraphSnapshot snapshot,
            List<MetadataV2Layer> candidatePublications,
            string? requiredProtocol)
    {
        if (!string.IsNullOrWhiteSpace(requiredProtocol))
        {
            var preferred = candidatePublications
                .Where(p =>
                    snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var s) &&
                    MetadataV2ServiceProtocols.IsProtocolEnabled(s, requiredProtocol))
                .OrderByDescending(p => MetadataV2ServiceProtocols.IsPreferredPublicationType(requiredProtocol, p.PublicationType))
                .ThenByDescending(p => p.IsPrimary)
                .FirstOrDefault();
            if (preferred is not null)
            {
                var preferredResource = snapshot.ResolveResource(preferred);
                var preferredService = snapshot.Index.ServicesById.GetValueOrDefault(preferred.ServiceId);
                return (preferred, preferredResource, preferredService, null);
            }
        }

        var publication = candidatePublications
            .OrderByDescending(p => p.IsPrimary)
            .ThenBy(p => snapshot.Index.ServicesById.TryGetValue(p.ServiceId, out var s) ? s.Metadata.Name : p.ServiceId,
                StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

        if (publication is null)
        {
            return (null, null, null, null);
        }

        return (publication, snapshot.ResolveResource(publication), snapshot.Index.ServicesById.GetValueOrDefault(publication.ServiceId), null);
    }

    // A grant for one edit operation does not authorize another; a null operation keeps the coarse any-write check for a mixed batch.
    public static async Task<MetadataV2ValidationResult> ValidateCollectionWriteAccessV2Async(
        HttpContext context,
        string collectionId,
        string? requiredProtocol = MetadataV2ServiceProtocols.OgcFeatures,
        AuthorizationOperation? operation = null,
        CancellationToken cancellationToken = default)
    {
        var validation = await ValidateCollectionWithAccessV2CoreAsync(
            context,
            collectionId,
            resolveByStorageLayerId: false,
            scope: AccessScope.Write,
            requiredProtocol: requiredProtocol,
            snapshot: null,
            preferExactPublicationId: false,
            preferAdvertisedCollectionId: false,
            cancellationToken: cancellationToken,
            operation: operation).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation;
        }

        var rbacError = operation is { } op
            ? await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                validation.Resource!,
                validation.Service,
                op,
                cancellationToken).ConfigureAwait(false)
            : await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                validation.Resource!,
                validation.Service,
                cancellationToken).ConfigureAwait(false);
        if (rbacError != null)
        {
            return new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                rbacError);
        }

        // Canonical-service boundary: a resource can be published through multiple services
        // but writes belong to the canonical (IsPrimary) publication. If the validated
        // publication is the secondary one, require the caller ALSO be authorized as
        // data-editor on the canonical service.
        var canonicalError = await EnforceCanonicalServiceWriteAccessAsync(
            context,
            (validation, operation),
            cancellationToken).ConfigureAwait(false);
        if (canonicalError != null)
        {
            return new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                canonicalError);
        }

        // Declared capabilities are an editing contract, not advisory text. The GSR
        // GeoServices edits handler already refuses an edit kind the publication never
        // declared; this surface did not, so a layer published with the default
        // ["Query","Extract"] capabilities accepted OGC API Features writes it never
        // advertised. Both surfaces now resolve capabilities the same way.
        var capabilityError = ValidateDeclaredEditCapability(context, validation, operation);
        if (capabilityError != null)
        {
            return new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                capabilityError);
        }

        // Storage-routing contract: refuse a mutation the managed feature writer cannot
        // land where the serving protocols read, instead of acknowledging a write that is
        // never readable back.
        var routingError = await ValidateWriteRoutingAsync(
            context, validation, cancellationToken).ConfigureAwait(false);
        if (routingError != null)
        {
            return new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                routingError);
        }

        return validation;
    }

    private static IResult? ValidateDeclaredEditCapability(
        HttpContext context,
        MetadataV2ValidationResult validation,
        AuthorizationOperation? operation)
    {
        if (operation is not { } requested)
        {
            return null;
        }

        var capability = FindUndeclaredEditCapability(validation.Service, validation.Publication, requested);
        return capability is null
            ? null
            : ValidateDeclaredEditCapability(context, validation.Service!, validation.Publication, capability);
    }

    // A publication that declares no capabilities keeps the legacy allow; a declared set that omits this operation rejects the mutation.
    internal static string? FindUndeclaredEditCapability(
        MetadataV2Service? service,
        MetadataV2Layer? publication,
        AuthorizationOperation operation)
    {
        if (service is null || MapToEditCapability(operation) is not { } capability)
        {
            return null;
        }

        return MetadataV2EditCapabilities.SupportsDeclared(service, publication, capability) == false
            ? capability
            : null;
    }

    internal static string DescribeUndeclaredEditCapability(string capability)
        => $"{capability} edits are not enabled for this collection.";

    internal static IResult? ValidateDeclaredEditCapability(
        HttpContext context,
        MetadataV2Service service,
        MetadataV2Layer? publication,
        string capability)
    {
        // Only a declared capability set that omits the operation is a denial. Metadata that
        // declares nothing at all (the v1-compatibility snapshot projects no capabilities onto
        // OGC API Features publications) makes no statement, and treating that silence as a
        // denial would take editing away from deployments that never opted out of it.
        if (MetadataV2EditCapabilities.SupportsDeclared(service, publication, capability) != false)
        {
            return null;
        }

        // 405 rather than 403: the collection is not writable in this way for anybody, so
        // this is a property of the resource and not of the caller's credentials. The Allow
        // header advertises the methods that remain available.
        context.Response.Headers.Allow = "GET, HEAD, OPTIONS";
        return StandardErrorHelpers.CreateMethodNotAllowed(
            context,
            DescribeUndeclaredEditCapability(capability),
            [$"Declare the {capability} capability on the publication before submitting {capability.ToLowerInvariant()} edits."]);
    }

    private static string? MapToEditCapability(AuthorizationOperation operation)
        => operation switch
        {
            AuthorizationOperation.Insert => MetadataV2EditCapabilities.Create,
            AuthorizationOperation.Update => MetadataV2EditCapabilities.Update,
            AuthorizationOperation.Delete => MetadataV2EditCapabilities.Delete,
            _ => null
        };

    // A write whose storage is not served by the managed writer returns 501 unless a bound source writer exists.
    private static async Task<IResult?> ValidateWriteRoutingAsync(
        HttpContext context,
        MetadataV2ValidationResult validation,
        CancellationToken cancellationToken)
    {
        if (validation.Resource is null || validation.Publication is null)
        {
            return null;
        }

        var snapshot = validation.Snapshot
            ?? await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        if (ManagedWriteStorage.SourceTableOf(snapshot, validation.Publication) is null)
        {
            return null;
        }

        if (await new PublicationEditTarget(snapshot, validation.Service, validation.Publication)
                .HasSourceWriterAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return StandardErrorHelpers.CreateNotImplemented(
            context,
            "This collection is published over an external source table, which this server cannot write through.",
            [
                // Generic on purpose: the storage schema and table are internal and never returned to a caller.
                "The managed feature writer cannot modify the table this collection is served from.",
                "Edit the source table directly and refresh the published layer, or republish the data into the managed feature store."
            ]);
    }

    // A write through a non-primary publication also requires data-editor authorization on the canonical service.
    internal static async Task<IResult?> EnforceCanonicalServiceWriteAccessAsync(
        HttpContext context,
        (MetadataV2ValidationResult Validation, AuthorizationOperation? Operation) write,
        CancellationToken cancellationToken)
    {
        var (validation, operation) = write;
        if (!validation.IsValid || validation.Resource is null || validation.Publication is null)
        {
            return null;
        }

        var decision = await EvaluateCanonicalServiceWriteAccessAsync(
            context,
            (new CanonicalWriteSource(validation.Publication, validation.Resource, validation.Snapshot), operation),
            cancellationToken).ConfigureAwait(false);
        return AccessPolicyHelpers.CreateAccessDeniedResult(context, decision);
    }

    // Every protocol uses the same canonical write decision and translates it to its own errors.
    internal static async Task<AccessDecision> EvaluateCanonicalServiceWriteAccessAsync(
        HttpContext context,
        (CanonicalWriteSource Source, AuthorizationOperation? Operation) write,
        CancellationToken cancellationToken)
    {
        var (source, operation) = write;
        var canonical = await ResolveCanonicalWriteServiceAsync(context, source, cancellationToken).ConfigureAwait(false);
        return canonical is { } target
            ? await ServiceDataEditorAuthorization.EvaluateResourceDataEditorAsync(
                context,
                new ServiceDataEditorAuthorization.ResourceWriteRequest(source.Resource, target.Service, operation),
                cancellationToken).ConfigureAwait(false)
            : AccessDecision.Allowed();
    }

    // The canonical service whose data-editor grant a write through a non-primary publication must also hold.
    // Null when the publication is itself primary or the resource has no visible primary publication.
    internal static async Task<CanonicalWriteService?> ResolveCanonicalWriteServiceAsync(
        HttpContext context,
        CanonicalWriteSource source,
        CancellationToken cancellationToken)
    {
        if (source.Publication.IsPrimary)
        {
            return null;
        }

        // Callers pass the snapshot they validated against so both lookups see one metadata version.
        var snapshot = source.Snapshot ?? await GetV2SnapshotAsync(context, cancellationToken).ConfigureAwait(false);
        // Not converted to `.FirstOrDefault(...)`: the predicate needs two intermediate
        // values computed per candidate (the resolved resource and the resolved service),
        // reused across the equality and visibility checks.
        foreach (var pub in snapshot.Graph.Publications.Where(pub => pub.IsPrimary && snapshot.IsRoutable(pub)))
        {
            var pubResource = snapshot.ResolveResource(pub);
            if (pubResource is null ||
                !string.Equals(pubResource.Metadata.Id, source.Resource.Metadata.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var pubService = snapshot.Index.ServicesById.TryGetValue(pub.ServiceId, out var resolvedPubService)
                ? resolvedPubService
                : null;
            if (TenantScopeHelpers.IsPublicationVisible(context, pub, pubResource, pubService))
            {
                return new CanonicalWriteService(pubService);
            }
        }

        // No primary publication declared — nothing to enforce.
        return null;
    }

    internal readonly record struct CanonicalWriteSource(
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        MetadataV2GraphSnapshot? Snapshot = null);

    internal readonly record struct CanonicalWriteService(MetadataV2Service? Service);

    public static async Task<MetadataV2ValidationResult> ValidateLayerWriteAccessV2Async(
        HttpContext context,
        int layerId,
        ValidationProtocol protocol,
        string? requiredProtocol = null,
        AuthorizationOperation? operation = null,
        CancellationToken cancellationToken = default)
    {
        var validation = await ValidateLayerDataEditorAccessV2Async(
            context,
            new LayerWrite(layerId, protocol, requiredProtocol, operation),
            cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation;
        }

        // Declared capabilities bound single-entity writes here exactly as they bound the
        // OGC API Features surface above. Callers that pass no operation keep the coarse
        // any-write behaviour.
        var capabilityError = ValidateDeclaredEditCapability(context, validation, operation);
        if (capabilityError != null)
        {
            return new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                capabilityError);
        }

        return validation;
    }

    // A bulk load into the layer's table is not a protocol edit, so the layer's declared edit capabilities do not
    // bound it; the caller's grant for the operation does.
    internal static Task<MetadataV2ValidationResult> ValidateLayerLoadAccessV2Async(
        HttpContext context,
        int layerId,
        AuthorizationOperation operation,
        CancellationToken cancellationToken)
        => ValidateLayerDataEditorAccessV2Async(
            context,
            new LayerWrite(layerId, ValidationProtocol.OgcFeatures, RequiredProtocol: null, operation),
            cancellationToken);

    private readonly record struct LayerWrite(
        int LayerId,
        ValidationProtocol Protocol,
        string? RequiredProtocol,
        AuthorizationOperation? Operation);

    private static async Task<MetadataV2ValidationResult> ValidateLayerDataEditorAccessV2Async(
        HttpContext context,
        LayerWrite write,
        CancellationToken cancellationToken)
    {
        var operation = write.Operation;
        var validation = await ValidateLayerWithAccessV2CoreAsync(
            context,
            write.LayerId,
            write.Protocol,
            AccessScope.Write,
            write.RequiredProtocol,
            operation,
            cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation;
        }

        // Per-operation authorization (BH3-001/BH3-014): when the caller supplies the specific
        // CRUD operation (OData POST=Insert / PATCH/PUT=Update / DELETE=Delete), the RBAC
        // data-editor gate bypass is narrowed to that operation so an insert-only grantee cannot
        // Update or Delete and vice-versa. Absent an operation, any write grant satisfies the gate.
        var rbacError = operation is { } op
            ? await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                validation.Resource!,
                validation.Service,
                op,
                cancellationToken).ConfigureAwait(false)
            : await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context,
                validation.Resource!,
                validation.Service,
                cancellationToken).ConfigureAwait(false);
        if (rbacError != null)
        {
            return new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                rbacError);
        }

        var canonicalError = await EnforceCanonicalServiceWriteAccessAsync(
            context,
            (validation, operation),
            cancellationToken).ConfigureAwait(false);
        return canonicalError == null
            ? validation
            : new MetadataV2ValidationResult(
                false,
                validation.Publication,
                validation.Resource,
                validation.Service,
                canonicalError);
    }
}
