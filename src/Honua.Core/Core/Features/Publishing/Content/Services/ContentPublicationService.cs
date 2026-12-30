// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Publishing.Content.Services;

public sealed class ContentPublicationService : IContentPublicationService
{
    private const int VersionPageSize = 100;
    private const int DefaultListLimit = 25;
    private const int MaxListLimit = 1_000;
    private const string RoutePathPrefix = "/api/v1/published/";

    // Client-supplied public-link tokens act as a bearer credential; a short token is
    // trivially brute-forceable against the unsalted SHA-256 hash if the policy store
    // ever leaks, so enforce a minimum length at the capture point.
    private const int MinPublicLinkTokenLength = 16;

    // Links are persisted inside the route's policy document; cap active links and prune
    // inactive (revoked/expired) entries once the list reaches capacity so repeated
    // rotations stay bounded while revocation history remains in the events table.
    private const int MaxPublicLinksPerRoute = 100;

    // Canonical WGS 84 lon/lat (EPSG:4326) and CRS84 identifiers, matched exactly so
    // identifiers that merely contain "4326"/"CRS84" are not mistaken for lon/lat and
    // clamped to [-180, 180] x [-90, 90].
    private static readonly HashSet<string> Wgs84LonLatCrs = new(StringComparer.OrdinalIgnoreCase)
    {
        "EPSG:4326",
        "4326",
        "urn:ogc:def:crs:EPSG::4326",
        "http://www.opengis.net/def/crs/EPSG/0/4326",
        "https://www.opengis.net/def/crs/EPSG/0/4326",
        "CRS84",
        "OGC:CRS84",
        "urn:ogc:def:crs:OGC:1.3:CRS84",
        "urn:ogc:def:crs:OGC::CRS84",
        "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
        "https://www.opengis.net/def/crs/OGC/1.3/CRS84",
    };

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ContentPublicationVersion>> EmptyVersionsByPublication =
        new Dictionary<string, IReadOnlyList<ContentPublicationVersion>>();

    private readonly IContentPublicationStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly IMetadataV2GraphProvider? _graphProvider;
    private readonly IPublishedServiceStore? _publishedServiceStore;
    private readonly ILogger<ContentPublicationService> _logger;

    public ContentPublicationService(
        IContentPublicationStore store,
        TimeProvider timeProvider,
        IMetadataV2GraphProvider? graphProvider,
        IPublishedServiceStore? publishedServiceStore,
        ILogger<ContentPublicationService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _graphProvider = graphProvider;
        _publishedServiceStore = publishedServiceStore;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task EnsureCanPublishAsync(PublishContentRequest request, CancellationToken cancellationToken = default)
        => ClaimableSlugAsync(request, cancellationToken);

    private async Task<string> ClaimableSlugAsync(PublishContentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateKind(request.Kind);
        ValidateBbox(request.DefaultViewBbox);
        ValidatePolicyShape(request.Policy);
        ContentPublicationBodyValidator.Validate(request.Kind, request.ContentPayload);

        var slug = ResolveRouteSlug(request);

        var existing = await _store.GetRouteBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            throw new ContentPublicationConflictException($"Route slug '{slug}' is already claimed by another publication.");
        }

        await ValidateDependenciesAsync(request.Dependencies, cancellationToken).ConfigureAwait(false);
        return slug;
    }

    public async Task<ContentPublicationDetail> PublishAsync(
        PublishContentRequest request,
        string actor,
        string? correlationId,
        CancellationToken cancellationToken = default)
    {
        var slug = await ClaimableSlugAsync(request, cancellationToken).ConfigureAwait(false);

        var now = _timeProvider.GetUtcNow();
        var publicationId = Guid.NewGuid().ToString("D");
        var versionId = Guid.NewGuid().ToString("D");
        var routePath = RoutePathPrefix + slug;
        // Normalize so the persisted policy always has non-null nested members, even
        // when the create payload only supplies a subset (e.g. {"visibility":"..."}).
        var policy = ContentPublicationPolicyNormalizer.Normalize(request.Policy);
        var contentHash = ResolveContentHash(request.ContentPayload, request.ContentHash);

        var version = new ContentPublicationVersion
        {
            PublicationId = publicationId,
            VersionId = versionId,
            Revision = 1,
            Kind = request.Kind,
            RouteSlug = slug,
            RoutePath = routePath,
            Title = request.Title,
            SourceContentId = request.SourceContentId,
            SourcePackageId = request.SourcePackageId,
            ContentHash = contentHash,
            ContentPayload = request.ContentPayload,
            ContentVersionId = request.ContentVersionId,
            SourceMetadataRevision = request.SourceMetadataRevision,
            SourceMetadataEtag = request.SourceMetadataEtag,
            AppManifestId = request.AppManifestId,
            AppBundleArtifactId = request.AppBundleArtifactId,
            DefaultViewBbox = request.DefaultViewBbox,
            Policy = policy,
            Dependencies = request.Dependencies ?? [],
            Provenance = request.Provenance ?? [],
            JobId = request.JobId,
            OperationId = request.OperationId,
            CorrelationId = correlationId,
            CreatedBy = actor,
            CreatedAt = now,
        };

        var route = new ContentPublicationRouteState
        {
            PublicationId = publicationId,
            RouteSlug = slug,
            RoutePath = routePath,
            Kind = request.Kind,
            ActiveVersionId = versionId,
            ActiveRevision = 1,
            PreviousVersionId = null,
            RollbackTargetVersionId = null,
            Lifecycle = ContentPublicationLifecycle.Active,
            Policy = policy,
            Generation = 1,
            Etag = ContentPublicationCrypto.NewEtag(),
            UpdatedBy = actor,
            UpdatedAt = now,
            CreatedAt = now,
        };

        var @event = BuildEvent(publicationId, ContentPublicationOperation.Publish, versionId, 1, slug, actor, correlationId, now, detail: ExposureEventDetail(policy));
        await _store.AppendVersionAndSetRouteAsync(version, route, @event, expectedEtag: null, cancellationToken).ConfigureAwait(false);

        ContentPublicationServiceLog.Published(_logger, publicationId, 1, request.Kind, slug, versionId);
        return new ContentPublicationDetail { Route = route, Versions = [version] };
    }

    public async Task<ContentPublicationDetail?> GetAsync(string publicationId, CancellationToken cancellationToken = default)
    {
        ValidatePublicationId(publicationId);

        var route = await _store.GetRouteByPublicationIdAsync(publicationId, cancellationToken).ConfigureAwait(false);
        if (route is null)
        {
            return null;
        }

        var versions = await _store.ListVersionsAsync(publicationId, VersionPageSize, cancellationToken).ConfigureAwait(false);
        return new ContentPublicationDetail { Route = route, Versions = versions };
    }

    public async Task<ContentPublicationListResponse> ListAsync(ContentPublicationListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = query.Limit <= 0 ? DefaultListLimit : Math.Min(query.Limit, MaxListLimit);
        var offset = DecodeListCursor(query.Cursor);
        var (routes, total) = await _store.ListRoutesAsync(query.Lifecycle, offset, limit, cancellationToken).ConfigureAwait(false);
        var versionsByPublication = routes.Count == 0
            ? EmptyVersionsByPublication
            : await _store.ListVersionsByPublicationIdsAsync(
                routes.Select(static route => route.PublicationId).ToArray(),
                VersionPageSize,
                cancellationToken).ConfigureAwait(false);

        var items = new List<ContentPublicationDetail>(routes.Count);
        foreach (var route in routes)
        {
            versionsByPublication.TryGetValue(route.PublicationId, out var versions);
            items.Add(new ContentPublicationDetail { Route = route, Versions = versions ?? [] });
        }

        var nextOffset = offset + items.Count;
        return new ContentPublicationListResponse
        {
            Items = items,
            Total = total,
            NextCursor = nextOffset < total ? EncodeListCursor(nextOffset) : null,
        };
    }

    public async Task<ContentPublicationVersion?> GetVersionAsync(string publicationId, string versionSelector, CancellationToken cancellationToken = default)
    {
        ValidatePublicationId(publicationId);

        if (string.IsNullOrWhiteSpace(versionSelector))
        {
            throw new ContentPublicationValidationException(
                "A version selector is required.",
                code: "publication.versionSelector.required",
                path: "/versionSelector");
        }

        if (TryParseRevision(versionSelector, out var revision))
        {
            return await _store.GetVersionByRevisionAsync(publicationId, revision, cancellationToken).ConfigureAwait(false);
        }

        if (Guid.TryParse(versionSelector, out _))
        {
            return await _store.GetVersionByIdAsync(publicationId, versionSelector, cancellationToken).ConfigureAwait(false);
        }

        throw new ContentPublicationValidationException(
            "Version selector must be a revision number, 'v{n}', or a version id.",
            code: "publication.versionSelector.invalid",
            path: "/versionSelector");
    }

    public async Task<ContentPublicationDetail> RepublishAsync(
        string publicationId,
        RepublishContentRequest request,
        string actor,
        string? correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePublicationId(publicationId);
        ValidateBbox(request.DefaultViewBbox);

        var route = await _store.GetRouteByPublicationIdAsync(publicationId, cancellationToken).ConfigureAwait(false)
            ?? throw new ContentPublicationNotFoundException("Publication not found.");
        EnsureEtagMatches(route, request.ExpectedEtag);

        ContentPublicationBodyValidator.Validate(route.Kind, request.ContentPayload);

        await ValidateDependenciesAsync(request.Dependencies, cancellationToken).ConfigureAwait(false);

        var now = _timeProvider.GetUtcNow();
        var maxRevision = await _store.GetMaxRevisionAsync(publicationId, cancellationToken).ConfigureAwait(false);
        var newRevision = maxRevision + 1;
        var versionId = Guid.NewGuid().ToString("D");
        var active = await _store.GetVersionByIdAsync(publicationId, route.ActiveVersionId, cancellationToken).ConfigureAwait(false);
        var content = CarryForwardKeptContent(request, active);

        var version = new ContentPublicationVersion
        {
            PublicationId = publicationId,
            VersionId = versionId,
            Revision = newRevision,
            Kind = route.Kind,
            RouteSlug = route.RouteSlug,
            RoutePath = route.RoutePath,
            Title = request.Title ?? active?.Title,
            SourceContentId = content.SourceContentId,
            SourcePackageId = content.SourcePackageId,
            ContentHash = ResolveContentHash(content.ContentPayload, content.ContentHash),
            ContentPayload = content.ContentPayload,
            ContentVersionId = content.ContentVersionId,
            SourceMetadataRevision = content.SourceMetadataRevision,
            SourceMetadataEtag = content.SourceMetadataEtag,
            AppManifestId = content.AppManifestId,
            AppBundleArtifactId = content.AppBundleArtifactId,
            DefaultViewBbox = content.DefaultViewBbox,
            Policy = route.Policy,
            Dependencies = content.Dependencies ?? [],
            Provenance = content.Provenance ?? [],
            JobId = request.JobId,
            OperationId = request.OperationId,
            CorrelationId = correlationId,
            CreatedBy = actor,
            CreatedAt = now,
        };

        var updatedRoute = route with
        {
            ActiveVersionId = versionId,
            ActiveRevision = newRevision,
            PreviousVersionId = route.ActiveVersionId,
            RollbackTargetVersionId = null,
            Generation = route.Generation + 1,
            Etag = ContentPublicationCrypto.NewEtag(),
            UpdatedBy = actor,
            UpdatedAt = now,
        };

        var @event = BuildEvent(publicationId, ContentPublicationOperation.Republish, versionId, newRevision, route.RouteSlug, actor, correlationId, now, detail: ExposureEventDetail(route.Policy));
        await _store.AppendVersionAndSetRouteAsync(version, updatedRoute, @event, expectedEtag: route.Etag, cancellationToken).ConfigureAwait(false);

        ContentPublicationServiceLog.Republished(_logger, publicationId, newRevision, route.RouteSlug, versionId);
        var versions = await _store.ListVersionsAsync(publicationId, VersionPageSize, cancellationToken).ConfigureAwait(false);
        return new ContentPublicationDetail { Route = updatedRoute, Versions = versions };
    }

    private static RepublishContentRequest CarryForwardKeptContent(
        RepublishContentRequest request,
        ContentPublicationVersion? active)
        => active is { ContentPayload: not null } && KeepsActiveContent(request, active)
            ? request with
            {
                ContentPayload = active.ContentPayload,
                SourceContentId = RequestedOrActive(request.SourceContentId, active.SourceContentId),
                SourcePackageId = RequestedOrActive(request.SourcePackageId, active.SourcePackageId),
                ContentVersionId = RequestedOrActive(request.ContentVersionId, active.ContentVersionId),
                AppManifestId = RequestedOrActive(request.AppManifestId, active.AppManifestId),
                AppBundleArtifactId = RequestedOrActive(request.AppBundleArtifactId, active.AppBundleArtifactId),
                SourceMetadataRevision = request.SourceMetadataRevision ?? active.SourceMetadataRevision,
                SourceMetadataEtag = RequestedOrActive(request.SourceMetadataEtag, active.SourceMetadataEtag),
                DefaultViewBbox = request.DefaultViewBbox ?? active.DefaultViewBbox,
                Dependencies = request.Dependencies ?? active.Dependencies,
                Provenance = request.Provenance ?? active.Provenance,
            }
            : request;

    private static bool KeepsActiveContent(RepublishContentRequest request, ContentPublicationVersion active)
        => string.IsNullOrEmpty(request.ContentPayload)
            && IsCompatible(request.ContentHash, active.ContentHash)
            && IsCompatible(request.SourceContentId, active.SourceContentId)
            && IsCompatible(request.SourcePackageId, active.SourcePackageId)
            && IsCompatible(request.ContentVersionId, active.ContentVersionId)
            && IsCompatible(request.AppManifestId, active.AppManifestId)
            && IsCompatible(request.AppBundleArtifactId, active.AppBundleArtifactId);

    // Naming a reference the active version never recorded annotates the kept document; only a different value replaces it.
    private static bool IsCompatible(string? requested, string? active)
        => string.IsNullOrWhiteSpace(requested)
            || string.IsNullOrWhiteSpace(active)
            || string.Equals(requested, active, StringComparison.Ordinal);

    private static string? RequestedOrActive(string? requested, string? active)
        => string.IsNullOrWhiteSpace(requested) ? active : requested;

    public async Task<ContentPublicationDetail> RollbackAsync(
        string publicationId,
        RollbackContentRequest request,
        string actor,
        string? correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePublicationId(publicationId);

        var route = await _store.GetRouteByPublicationIdAsync(publicationId, cancellationToken).ConfigureAwait(false)
            ?? throw new ContentPublicationNotFoundException("Publication not found.");
        EnsureEtagMatches(route, request.ExpectedEtag);

        ContentPublicationVersion? target;
        if (!string.IsNullOrWhiteSpace(request.TargetVersionId))
        {
            target = await _store.GetVersionByIdAsync(publicationId, request.TargetVersionId!, cancellationToken).ConfigureAwait(false);
        }
        else if (request.TargetRevision is { } targetRevision)
        {
            target = await _store.GetVersionByRevisionAsync(publicationId, targetRevision, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new ContentPublicationValidationException(
                "A rollback target (targetVersionId or targetRevision) is required.",
                code: "publication.rollback.target.required",
                path: "/targetVersionId");
        }

        if (target is null)
        {
            throw new ContentPublicationValidationException(
                "The rollback target version was not found.",
                code: "publication.rollback.target.notFound",
                path: "/targetVersionId");
        }

        if (string.Equals(target.VersionId, route.ActiveVersionId, StringComparison.Ordinal))
        {
            throw new ContentPublicationValidationException(
                "The rollback target is already the active version.",
                code: "publication.rollback.target.active",
                path: "/targetVersionId");
        }

        var now = _timeProvider.GetUtcNow();
        var updatedRoute = route with
        {
            ActiveVersionId = target.VersionId,
            ActiveRevision = target.Revision,
            PreviousVersionId = route.ActiveVersionId,
            RollbackTargetVersionId = target.VersionId,
            Generation = route.Generation + 1,
            Etag = ContentPublicationCrypto.NewEtag(),
            UpdatedBy = actor,
            UpdatedAt = now,
        };

        var @event = BuildEvent(publicationId, ContentPublicationOperation.Rollback, target.VersionId, target.Revision, route.RouteSlug, actor, correlationId, now, detail: ExposureEventDetail(route.Policy));
        await _store.SetRouteAsync(updatedRoute, @event, expectedEtag: route.Etag, cancellationToken).ConfigureAwait(false);

        ContentPublicationServiceLog.RolledBack(_logger, publicationId, target.Revision, route.RouteSlug, target.VersionId);
        var versions = await _store.ListVersionsAsync(publicationId, VersionPageSize, cancellationToken).ConfigureAwait(false);
        return new ContentPublicationDetail { Route = updatedRoute, Versions = versions };
    }

    public async Task<ContentPublicationPolicyUpdateResult> UpdatePolicyAsync(
        string publicationId,
        UpdatePublicationPolicyRequest request,
        string actor,
        string? correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePublicationId(publicationId);

        var route = await _store.GetRouteByPublicationIdAsync(publicationId, cancellationToken).ConfigureAwait(false)
            ?? throw new ContentPublicationNotFoundException("Publication not found.");
        EnsureEtagMatches(route, request.ExpectedEtag);

        if (request.Embed is not null)
        {
            ValidateEmbedPolicy(request.Embed);
        }

        var now = _timeProvider.GetUtcNow();
        // Normalize so nested policy members are never null. A route persisted from a
        // minimal create payload (e.g. {"visibility":"organization"}) can round-trip
        // with null nested objects because JSON deserialization does not run the record
        // property initializers for absent members. Coalesce defensively here so the
        // delta-apply logic below cannot dereference a null nested member.
        var current = ContentPublicationPolicyNormalizer.Normalize(route.Policy);

        // Apply scalar policy deltas.
        var share = request.Share ?? current.Share;
        var embed = request.Embed ?? current.Embed;
        var service = request.Service ?? current.Service;
        var visibility = request.Visibility ?? current.Visibility;
        if (request.Visibility.HasValue)
        {
            ValidateVisibility(request.Visibility.Value);
        }

        var access = request.Access ?? current.Access;

        ValidatePublicLinkMutations(request);

        var links = current.PublicLink.Links.ToList();
        var publicLinkEnabled = request.PublicLinkEnabled ?? current.PublicLink.Enabled;
        string? createdLinkId = null;
        string? createdRawToken = null;
        var operation = ContentPublicationOperation.PolicyUpdate;

        if (request.RevokePublicLinkId is { Length: > 0 } revokeId)
        {
            var index = links.FindIndex(l => string.Equals(l.LinkId, revokeId, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new ContentPublicationValidationException(
                    "The public link to revoke was not found.",
                    code: "publication.publicLink.revoke.notFound",
                    path: "/revokePublicLinkId");
            }

            links[index] = links[index] with { Revoked = true, RevokedAt = now };
            operation = ContentPublicationOperation.PublicLinkRevoke;
        }

        if (request.CreatePublicLink is { } linkRequest)
        {
            EnsurePublicLinkCapacity(links, now);

            var (linkExpiresAt, expiryError) = PublicLinkLifetime.Resolve(linkRequest.ExpiresAt, now);
            if (expiryError is not null)
            {
                throw new ContentPublicationValidationException(
                    $"Public link {expiryError}",
                    code: "publication.publicLink.create.expiresAt.invalid",
                    path: "/createPublicLink/expiresAt");
            }

            createdLinkId = Guid.NewGuid().ToString("N");
            string? tokenHash = null;
            string? algorithm = null;
            if (!string.IsNullOrEmpty(linkRequest.Token))
            {
                if (linkRequest.Token.Length < MinPublicLinkTokenLength)
                {
                    throw new ContentPublicationValidationException(
                        $"Public link tokens must be at least {MinPublicLinkTokenLength} characters.",
                        code: "publication.publicLink.create.token.tooShort",
                        path: "/createPublicLink/token");
                }

                createdRawToken = linkRequest.Token;
                tokenHash = ContentPublicationCrypto.HashToken(linkRequest.Token);
                algorithm = ContentPublicationCrypto.TokenHashAlgorithm;
            }

            links.Add(new ContentPublicLink
            {
                LinkId = createdLinkId,
                TokenHash = tokenHash,
                TokenHashAlgorithm = algorithm,
                Label = linkRequest.Label,
                CreatedBy = actor,
                CreatedAt = now,
                ExpiresAt = linkExpiresAt,
                Revoked = false,
            });
            // Creating a link implicitly enables the feature for the route.
            publicLinkEnabled = true;
            operation = ContentPublicationOperation.PublicLinkCreate;
        }

        var newPolicy = current with
        {
            Visibility = visibility,
            Access = access,
            Share = share,
            Embed = embed,
            Service = service,
            PublicLink = new ContentPublicLinkPolicy { Enabled = publicLinkEnabled, Links = links },
        };

        var updatedRoute = route with
        {
            Policy = newPolicy,
            Generation = route.Generation + 1,
            Etag = ContentPublicationCrypto.NewEtag(),
            UpdatedBy = actor,
            UpdatedAt = now,
        };

        var @event = BuildEvent(publicationId, operation, route.ActiveVersionId, route.ActiveRevision, route.RouteSlug, actor, correlationId, now, detail: ExposureEventDetail(newPolicy));
        await _store.SetRouteAsync(updatedRoute, @event, expectedEtag: route.Etag, cancellationToken).ConfigureAwait(false);

        ContentPublicationServiceLog.PolicyUpdated(_logger, publicationId, route.RouteSlug, operation);
        var versions = await _store.ListVersionsAsync(publicationId, VersionPageSize, cancellationToken).ConfigureAwait(false);
        return new ContentPublicationPolicyUpdateResult
        {
            Detail = new ContentPublicationDetail { Route = updatedRoute, Versions = versions },
            CreatedPublicLinkId = createdLinkId,
            CreatedPublicLinkToken = createdRawToken,
        };
    }

    public async Task<ContentPublicationRouteState?> ResolveRouteAsync(string routeSlug, CancellationToken cancellationToken = default)
    {
        if (!ContentPublicationSlug.TryNormalize(routeSlug, out var slug))
        {
            return null;
        }

        return await _store.GetRouteBySlugAsync(slug, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidatePublicLinkMutations(UpdatePublicationPolicyRequest request)
    {
        if (request.CreatePublicLink is null)
        {
            return;
        }

        if (request.RevokePublicLinkId is { Length: > 0 })
        {
            throw new ContentPublicationValidationException(
                "Cannot revoke and create a public link in the same policy update.",
                code: "publication.publicLink.conflictingMutations",
                path: "/createPublicLink");
        }

        if (request.PublicLinkEnabled == false)
        {
            throw new ContentPublicationValidationException(
                "Cannot disable public links while creating a public link.",
                code: "publication.publicLink.disabledWithCreate",
                path: "/publicLinkEnabled");
        }
    }

    private static void EnsurePublicLinkCapacity(List<ContentPublicLink> links, DateTimeOffset now)
    {
        var activeCount = links.Count(l => IsActivePublicLink(l, now));
        if (activeCount >= MaxPublicLinksPerRoute)
        {
            throw new ContentPublicationValidationException(
                $"A publication route supports at most {MaxPublicLinksPerRoute} active public links.",
                code: "publication.publicLink.create.limitExceeded",
                path: "/createPublicLink");
        }

        while (links.Count >= MaxPublicLinksPerRoute)
        {
            var inactiveIndex = links.FindIndex(l => !IsActivePublicLink(l, now));
            if (inactiveIndex < 0)
            {
                break;
            }

            links.RemoveAt(inactiveIndex);
        }
    }

    private static bool IsActivePublicLink(ContentPublicLink link, DateTimeOffset now)
        => !link.Revoked && (!link.ExpiresAt.HasValue || link.ExpiresAt.Value > now);

    private static void EnsureEtagMatches(ContentPublicationRouteState route, string? expectedEtag)
    {
        if (expectedEtag is { Length: > 0 } && !string.Equals(route.Etag, expectedEtag, StringComparison.Ordinal))
        {
            throw new ContentPublicationConflictException("Route was modified concurrently (etag mismatch).");
        }
    }

    private static void ValidatePublicationId(string publicationId)
    {
        if (!Guid.TryParse(publicationId, out _))
        {
            throw new ContentPublicationValidationException(
                "publicationId must be a valid GUID.",
                code: "publication.publicationId.invalid",
                path: "/publicationId");
        }
    }

    private static string? ResolveContentHash(string? payload, string? precomputedHash)
    {
        if (!string.IsNullOrEmpty(payload))
        {
            return ContentPublicationCrypto.Sha256Hex(payload);
        }

        return string.IsNullOrWhiteSpace(precomputedHash) ? null : precomputedHash;
    }

    // A slug the caller chose is used exactly as given or refused, so the route never lands on a URL nobody asked for.
    private static string ResolveRouteSlug(PublishContentRequest request)
    {
        if (request.RouteSlug is null)
        {
            return ContentPublicationSlug.Normalize(null, request.Title);
        }

        return ContentPublicationSlug.TryNormalize(request.RouteSlug, out var canonical)
            && string.Equals(canonical, request.RouteSlug, StringComparison.Ordinal)
            ? canonical
            : throw new ContentPublicationValidationException(
                ContentPublicationSlug.DescribeUnusable(request.RouteSlug),
                code: "publication.routeSlug.invalid",
                path: "/routeSlug");
    }

    private static void ValidateKind(ContentPublicationKind kind)
    {
        if (!IsDefinedKind(kind))
        {
            throw new ContentPublicationValidationException(
                "kind is not a defined content publication kind.",
                code: "publication.kind.invalid",
                path: "/kind");
        }
    }

    private static void ValidatePolicyShape(ContentPublicationPolicy? policy)
    {
        if (policy is null)
        {
            return;
        }

        ValidateVisibility(policy.Visibility);

        if (policy.Embed is { } embed)
        {
            ValidateEmbedPolicy(embed);
        }

        ValidatePublicLinks(policy.PublicLink?.Links ?? []);
    }

    private static void ValidatePublicLinks(IReadOnlyList<ContentPublicLink> links)
    {
        if (links.Any(ContentPublicLinkVerifier.LacksItsTokenHash))
        {
            throw new ContentPublicationValidationException(
                "A public link with a token needs its token hash. Create the link with createPublicLink instead.",
                code: "publication.publicLink.tokenHash.required",
                path: "/policy/publicLink/links");
        }
    }

    private static void ValidateVisibility(ContentPublicationVisibility visibility)
    {
        if (!IsDefinedVisibility(visibility))
        {
            throw new ContentPublicationValidationException(
                "visibility is not a defined content publication visibility scope.",
                code: "publication.visibility.invalid",
                path: "/policy/visibility");
        }
    }

    private static void ValidateEmbedPolicy(ContentEmbedPolicy embed)
    {
        if (!embed.AllowEmbedding)
        {
            return;
        }

        // allowedOrigins are compared against request origins; frameAncestors are
        // written into the Content-Security-Policy header on embed reads. Both are
        // single space-delimited tokens, so reject empty, whitespace, control
        // characters, semicolons (CSP directive separators), and commas (CSP policy
        // separators) here to keep malformed or injected directives out of
        // persistence and off the response header path.
        ValidateEmbedTokens(embed.AllowedOrigins, "embed.allowedOrigins");
        ValidateEmbedTokens(embed.FrameAncestors, "embed.frameAncestors");
    }

    private static void ValidateEmbedTokens(IReadOnlyList<string>? tokens, string field)
    {
        if (tokens is null)
        {
            return;
        }

        if (tokens.Any(token => string.IsNullOrWhiteSpace(token) || ContainsInvalidEmbedTokenChar(token)))
        {
            throw new ContentPublicationValidationException(
                $"{field} entries must be non-empty values without whitespace, control characters, semicolons, or commas.",
                code: "publication.embed.token.invalid",
                path: "/policy/" + field.Replace('.', '/'));
        }
    }

    private static bool ContainsInvalidEmbedTokenChar(string value)
        => value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character is ';' or ',');

    private static void ValidateBbox(ContentPublicationBbox? bbox)
    {
        if (bbox is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(bbox.Crs))
        {
            throw new ContentPublicationValidationException(
                "defaultViewBbox.crs must be declared.",
                code: "publication.bbox.crs.required",
                path: "/defaultViewBbox/crs");
        }

        if (bbox.MinX > bbox.MaxX || bbox.MinY > bbox.MaxY)
        {
            throw new ContentPublicationValidationException(
                "defaultViewBbox minimum must not exceed maximum.",
                code: "publication.bbox.order",
                path: "/defaultViewBbox");
        }

        if (IsWgs84(bbox.Crs)
            && (bbox.MinX < -180 || bbox.MaxX > 180 || bbox.MinY < -90 || bbox.MaxY > 90))
        {
            throw new ContentPublicationValidationException(
                "defaultViewBbox is out of range for EPSG:4326 lon/lat.",
                code: "publication.bbox.range",
                path: "/defaultViewBbox");
        }
    }

    private static bool IsWgs84(string crs)
        => Wgs84LonLatCrs.Contains(crs.Trim());

    // Same opaque offset cursor as the neighboring console content list: base64 of a
    // decimal index. A missing or unreadable cursor starts at the first page.
    private static int DecodeListCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0;
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(cursor.Trim()));
            return int.TryParse(decoded, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index > 0
                ? index
                : 0;
        }
        catch (FormatException)
        {
            return 0;
        }
    }

    private static string EncodeListCursor(int index)
    {
        var bytes = Encoding.UTF8.GetBytes(index.ToString(CultureInfo.InvariantCulture));
        return Convert.ToBase64String(bytes);
    }

    private static bool TryParseRevision(string selector, out long revision)
    {
        var trimmed = selector.Trim();
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
        {
            trimmed = trimmed[1..];
        }

        return long.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out revision)
            && revision > 0;
    }

    private async Task ValidateDependenciesAsync(IReadOnlyList<ContentPublicationDependencyRef>? dependencies, CancellationToken cancellationToken)
    {
        if (dependencies is null || dependencies.Count == 0)
        {
            return;
        }

        MetadataV2GraphSnapshot? snapshot = null;
        foreach (var dependency in dependencies)
        {
            ValidateDependencyKind(dependency.Kind);

            if (string.IsNullOrWhiteSpace(dependency.RefId))
            {
                throw new ContentPublicationValidationException(
                    "Each dependency must carry a non-empty refId.",
                    code: "publication.dependency.refId.required",
                    path: "/dependencies");
            }

            switch (dependency.Kind)
            {
                case ContentPublicationDependencyKind.Service:
                case ContentPublicationDependencyKind.Dataset:
                case ContentPublicationDependencyKind.Layer:
                    if (_graphProvider is null)
                    {
                        // Graph not registered in this deployment: cannot validate, accept opaquely.
                        break;
                    }

                    snapshot ??= await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
                    if (!GraphContains(snapshot, dependency.Kind, dependency.RefId))
                    {
                        throw new ContentPublicationDependencyException(
                            $"Dependency '{dependency.Kind}' '{dependency.RefId}' was not found in the Metadata v2 graph.");
                    }

                    break;

                case ContentPublicationDependencyKind.PublishedService:
                    if (_publishedServiceStore is null)
                    {
                        throw new ContentPublicationDependencyException(
                            "Published service registry is unavailable; cannot validate published-service dependency.",
                            statusCode: 503);
                    }

                    var record = await _publishedServiceStore.GetAsync(dependency.RefId, cancellationToken).ConfigureAwait(false);
                    if (record is null)
                    {
                        throw new ContentPublicationDependencyException($"Published service '{dependency.RefId}' was not found.");
                    }

                    break;

                default:
                    // Deployment / Map / App / result-package / report / provenance-item:
                    // no canonical store is wired in this ticket, so references are accepted opaquely
                    // rather than fabricating package state.
                    break;
            }
        }
    }

    private static void ValidateDependencyKind(ContentPublicationDependencyKind kind)
    {
        if (!IsDefinedDependencyKind(kind))
        {
            throw new ContentPublicationValidationException(
                "dependency.kind is not a defined content publication dependency kind.",
                code: "publication.dependency.kind.invalid",
                path: "/dependencies");
        }
    }

    private static bool GraphContains(MetadataV2GraphSnapshot snapshot, ContentPublicationDependencyKind kind, string refId)
        => kind switch
        {
            ContentPublicationDependencyKind.Service => snapshot.Index.ServicesById.ContainsKey(refId),
            ContentPublicationDependencyKind.Dataset => snapshot.Index.ResourcesById.ContainsKey(refId),
            ContentPublicationDependencyKind.Layer => snapshot.Index.PublicationsById.ContainsKey(refId),
            _ => true,
        };

    private static bool IsDefinedKind(ContentPublicationKind kind)
        => kind is ContentPublicationKind.Map
            or ContentPublicationKind.Dashboard
            or ContentPublicationKind.Report
            or ContentPublicationKind.App;

    private static bool IsDefinedVisibility(ContentPublicationVisibility visibility)
        => visibility is ContentPublicationVisibility.Private
            or ContentPublicationVisibility.Organization
            or ContentPublicationVisibility.Team
            or ContentPublicationVisibility.Public;

    private static bool IsDefinedDependencyKind(ContentPublicationDependencyKind kind)
        => kind is ContentPublicationDependencyKind.Service
            or ContentPublicationDependencyKind.Dataset
            or ContentPublicationDependencyKind.Layer
            or ContentPublicationDependencyKind.PublishedService
            or ContentPublicationDependencyKind.Deployment
            or ContentPublicationDependencyKind.Map
            or ContentPublicationDependencyKind.App
            or ContentPublicationDependencyKind.ResultPackage
            or ContentPublicationDependencyKind.Report
            or ContentPublicationDependencyKind.ProvenanceItem;

    private static string? ExposureEventDetail(ContentPublicationPolicy policy)
        => policy.Visibility == ContentPublicationVisibility.Public || policy.Share.AllowAnonymous
            ? "public"
            : null;

    private static ContentPublicationEvent BuildEvent(
        string publicationId,
        ContentPublicationOperation operation,
        string? versionId,
        long? revision,
        string routeSlug,
        string actor,
        string? correlationId,
        DateTimeOffset now,
        string? detail)
        => new()
        {
            EventId = Guid.NewGuid().ToString("D"),
            PublicationId = publicationId,
            Operation = operation,
            VersionId = versionId,
            Revision = revision,
            RouteSlug = routeSlug,
            Actor = actor,
            CorrelationId = correlationId,
            Detail = detail,
            CreatedAt = now,
        };
}
