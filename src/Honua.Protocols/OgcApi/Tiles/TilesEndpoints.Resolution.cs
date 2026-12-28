// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using SkiaSharp;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.Ogc.Api.Tiles;

internal static partial class TilesEndpoints
{
    private static async Task<(TileRequestLayer[] Layers, IResult? Error)> ResolveDatasetLayersAsync(
        string? collections,
        IMetadataV2GraphProvider graphProvider,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(collections))
        {
            var accessibleLayersByView = new Dictionary<(string DatasetId, string Filters), TileRequestLayer>();
            var requiresAuth = false;
            var hasDenied = false;

            foreach (var publication in snapshot.Graph.Publications)
            {
                if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service) ||
                    !MetadataV2ServiceProtocols.IsProtocolEnabled(service, publication, OgcApiTilesProtocol))
                {
                    continue;
                }

                var resource = snapshot.ResolveResource(publication);
                if (!snapshot.IsRoutable(publication))
                {
                    continue;
                }
                if (!TenantScopeHelpers.IsPublicationVisible(context, publication, resource!, service))
                {
                    continue;
                }

                // Tiles are a read surface: consult the per-operation resolver for
                // the query grant first, matching ResolveCollectionLayer so
                // both tile routes enforce the same authorization.
                var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
                    context,
                    resource!,
                    service,
                    AuthorizationOperation.Query,
                    cancellationToken).ConfigureAwait(false);

                if (decision.IsAllowed
                    && await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                        context, resource!, cancellationToken).ConfigureAwait(false) is { } callerResource)
                {
                    var layer = CreateTileRequestLayer(snapshot, publication, service, callerResource);
                    var view = LayerReadSecurityTarget.ViewOf(snapshot, callerResource, publication);
                    if (layer is not null &&
                        (!accessibleLayersByView.TryGetValue(view, out var existing) ||
                         (publication.IsPrimary && !existing.Publication.IsPrimary)))
                    {
                        accessibleLayersByView[view] = layer;
                    }
                    continue;
                }

                hasDenied = true;
                if (decision.RequiresAuthentication)
                {
                    requiresAuth = true;
                }
            }

            var accessibleLayersArray = accessibleLayersByView.Values
                .OrderBy(layer => layer.PublicLayerId)
                .ThenBy(layer => layer.CollectionId, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (accessibleLayersArray.Length == 0)
            {
                if (hasDenied)
                {
                    return (Array.Empty<TileRequestLayer>(), requiresAuth
                        ? StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage)
                        : StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage));
                }

                return (Array.Empty<TileRequestLayer>(), StandardErrorHelpers.CreateNotFound(context, "No collections are available."));
            }

            return (accessibleLayersArray, null);
        }

        if (!TryParseCollectionIds(collections, out var collectionIds, out var parseError))
        {
            return (Array.Empty<TileRequestLayer>(), StandardErrorHelpers.CreateBadRequest(context, parseError ?? "Invalid collections parameter."));
        }

        var selectedLayers = new List<TileRequestLayer>(collectionIds.Length);
        foreach (var collectionId in collectionIds)
        {
            var resolution = await ResolveCollectionLayer(context, snapshot, collectionId, missingCollectionIsBadRequest: true, cancellationToken).ConfigureAwait(false);
            if (resolution.Error is not null)
            {
                return (Array.Empty<TileRequestLayer>(), resolution.Error);
            }

            selectedLayers.Add(resolution.Layer!);
        }

        return (selectedLayers.ToArray(), null);
    }

    private static bool TryParseCollectionIds(string collections, out string[] collectionIds, out string? error)
    {
        collectionIds = Array.Empty<string>();
        error = null;

        if (HasEmptyCommaSeparatedToken(collections))
        {
            error = "Invalid collections parameter.";
            return false;
        }

        var values = collections.Split(',', StringSplitOptions.TrimEntries);
        if (values.Length == 0)
        {
            error = "Invalid collections parameter.";
            return false;
        }

        var parsedIds = new List<string>(values.Length);
        foreach (var value in (values).Select(rawValue => ExtractCollectionId(rawValue)))
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                error = "Invalid collections parameter.";
                return false;
            }

            if (!parsedIds.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                parsedIds.Add(value);
            }

            if (parsedIds.Count > MaxCollectionsPerDatasetRasterTileRequest)
            {
                error = $"At most {MaxCollectionsPerDatasetRasterTileRequest} collections may be requested per dataset tile request.";
                return false;
            }
        }

        if (parsedIds.Count == 0)
        {
            error = "Invalid collections parameter.";
            return false;
        }

        collectionIds = parsedIds.ToArray();

        return true;
    }

    private static async Task<TileRequestLayerResolution> ResolveCollectionLayer(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        string collectionId,
        bool missingCollectionIsBadRequest,
        CancellationToken cancellationToken)
    {
        if (int.TryParse(collectionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return await ResolveNumericCollectionLayer(context, (snapshot, collectionId, missingCollectionIsBadRequest), cancellationToken).ConfigureAwait(false);
        }

        var publication = FindCollectionPublication(context, snapshot, collectionId, requireProtocol: true, out var service);
        if (publication is null || service is null)
        {
            var existsWithoutProtocol = FindCollectionPublication(context, snapshot, collectionId, requireProtocol: false, out _) is not null;
            var error = existsWithoutProtocol || !missingCollectionIsBadRequest
                ? StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.")
                : StandardErrorHelpers.CreateBadRequest(context, $"Collection '{collectionId}' not found.");
            return new TileRequestLayerResolution(null, error);
        }

        var resource = snapshot.ResolveResource(publication);
        if (resource is null)
        {
            var error = missingCollectionIsBadRequest
                ? StandardErrorHelpers.CreateBadRequest(context, $"Collection '{collectionId}' not found.")
                : StandardErrorHelpers.CreateNotFound(context, $"Collection '{collectionId}' not found.");
            return new TileRequestLayerResolution(null, error);
        }

        // Tiles are a read surface: consult the per-operation resolver for the
        // query grant first, falling back to the coarse AccessPolicy.
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError is not null)
        {
            return new TileRequestLayerResolution(null, accessError);
        }

        LayerValidationHelpers.EnsureNameLeadsTo(snapshot, publication, collectionId);
        SharedCacheResponse.UsePublication(context, service, publication);
        if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, resource, cancellationToken)
                .ConfigureAwait(false) is not { } callerResource)
        {
            return new TileRequestLayerResolution(
                null, StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage));
        }

        var layer = CreateTileRequestLayer(snapshot, publication, service, callerResource);
        if (layer is null)
        {
            return new TileRequestLayerResolution(
                null,
                StandardErrorHelpers.CreateInternalServerError(
                    context,
                    $"Collection '{collectionId}' is not bound to a storage layer."));
        }

        return new TileRequestLayerResolution(layer, null);
    }

    private static async Task<TileRequestLayerResolution> ResolveNumericCollectionLayer(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, string CollectionId, bool MissingIsBadRequest) lookup,
        CancellationToken cancellationToken)
    {
        var snapshot = lookup.Snapshot;
        var collectionId = lookup.CollectionId;
        var validation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context, collectionId, snapshot, requiredProtocol: OgcApiTilesProtocol,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            var error = lookup.MissingIsBadRequest && validation.Publication is null &&
                validation.ErrorResult is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound }
                ? StandardErrorHelpers.CreateBadRequest(context, $"Collection '{collectionId}' not found.")
                : validation.ErrorResult;
            return new TileRequestLayerResolution(null, error);
        }

        if (await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(context, validation.Resource!, cancellationToken)
                .ConfigureAwait(false) is not { } callerResource)
        {
            return new TileRequestLayerResolution(
                null, StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage));
        }

        var layer = CreateTileRequestLayer(snapshot, validation.Publication!, validation.Service!, callerResource);
        return new TileRequestLayerResolution(layer, layer is null
            ? StandardErrorHelpers.CreateInternalServerError(context, $"Collection '{collectionId}' is not bound to a storage layer.")
            : null);
    }

    private static MetadataV2Layer? FindCollectionPublication(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        string collectionId,
        bool requireProtocol,
        out MetadataV2Service? service)
    {
        service = null;
        var selected = SelectTileCollectionPublication(
            context,
            snapshot,
            requireProtocol,
            publication => string.Equals(
                LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, snapshot.ResolveResource(publication)),
                collectionId,
                StringComparison.OrdinalIgnoreCase));
        selected ??= SelectTileCollectionPublication(
            context,
            snapshot,
            requireProtocol,
            publication => string.Equals(publication.Metadata.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        selected ??= SelectTileCollectionPublication(
            context,
            snapshot,
            requireProtocol,
            publication => MatchesCollectionId(snapshot, publication, collectionId));
        if (selected is null ||
            !snapshot.Index.ServicesById.TryGetValue(selected.ServiceId, out service))
        {
            return null;
        }

        return selected;
    }

    private static MetadataV2Layer? SelectTileCollectionPublication(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        bool requireProtocol,
        Func<MetadataV2Layer, bool> matches)
    {
        return LayerValidationHelpers.SelectMatchingCollectionPublication(
            snapshot.Graph.Publications,
            matches,
            publication =>
            {
                if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var candidateService))
                {
                    return false;
                }

                var resource = snapshot.ResolveResource(publication);
                return snapshot.IsRoutable(publication) &&
                    TenantScopeHelpers.IsPublicationVisible(context, publication, resource, candidateService);
            },
            publication => !requireProtocol ||
                (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var candidateService) &&
                 MetadataV2ServiceProtocols.IsProtocolEnabled(candidateService, publication, OgcApiTilesProtocol)),
            publication => MetadataV2ServiceProtocols.IsPreferredPublicationType(
                OgcApiTilesProtocol,
                publication.PublicationType));
    }

    private static bool MatchesCollectionId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        string collectionId)
    {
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
}
