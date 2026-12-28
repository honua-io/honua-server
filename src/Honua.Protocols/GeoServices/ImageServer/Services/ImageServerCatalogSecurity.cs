// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.ImageServer.Services;

internal static class ImageServerCatalogSecurity
{
    public static Task<ImmutableArray<string>> ResolveMasksAsync(
        HttpContext context, MetadataV2Object? resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return context.RequestServices.GetRequiredService<IFieldMaskSource>()
            .ResolveAsync(resource, cancellationToken);
    }

    public static async Task<ImmutableArray<string>> ResolveMasksAsync(
        HttpContext context, int layerId, CancellationToken cancellationToken)
    {
        var snapshot = await context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context);
        return await ResolveMasksAsync(context, resolved?.Resource, cancellationToken).ConfigureAwait(false);
    }

    public static Task<ImmutableArray<string>> TryResolveMasksAsync(
        HttpContext context, MetadataV2Object? resource, CancellationToken cancellationToken)
    {
        if (resource is null || context.RequestServices.GetService<IFieldMaskSource>() is not { } maskSource)
        {
            return Task.FromResult(ImmutableArray<string>.Empty);
        }

        return maskSource.ResolveAsync(resource, cancellationToken);
    }

    public static async Task<ImmutableArray<string>> TryResolveMasksAsync(
        HttpContext context, int layerId, CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IFieldMaskSource>() is not { } maskSource ||
            context.RequestServices.GetService<IMetadataV2GraphProvider>() is not { } graphProvider)
        {
            return ImmutableArray<string>.Empty;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resolved = ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context);
        if (resolved?.Resource is not { } resource)
        {
            return ImmutableArray<string>.Empty;
        }

        return await maskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    // Authorizes reads against a secondary storage layer (such as a DEM referenced by raster_sensor_metadata.dem_source)
    // using the same tenant visibility and resource/service access policies enforced on primary ImageServer layers.
    public static async Task<IResult?> AuthorizeSecondaryLayerReadAsync(
        HttpContext context,
        int secondaryLayerId,
        CancellationToken cancellationToken)
    {
        if (context.RequestServices.GetService<IMetadataV2GraphProvider>() is not { } graphProvider)
        {
            return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var pinned = ImageServerV2Lookups.FindPinnedStorageLayer(snapshot, secondaryLayerId);
        var resources = RasterSourcesOf(snapshot, secondaryLayerId, pinned?.Resource);
        if (resources.Length == 0)
        {
            return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }
        foreach (var resource in resources)
        {
            var services = PublishingServices(snapshot, resource, pinned);
            if (await AuthorizeThroughAnyServiceAsync(context, (resource, services), cancellationToken)
                    .ConfigureAwait(false) is { } accessError)
            {
                return accessError;
            }
        }

        return null;
    }

    // The pixels come from raster storage, so a feature layer that shares the number never supplies the policy while a raster
    // does. Published rasters are preferred, and the caller needs access to every one that remains.
    private static MetadataV2Object[] RasterSourcesOf(
        MetadataV2GraphSnapshot snapshot, int storageLayerId, MetadataV2Object? pinned)
    {
        var publishedRasters = ImageServerV2Lookups.PublishedRasters(snapshot, storageLayerId);
        if (publishedRasters.Length > 0)
        {
            return publishedRasters;
        }

        var resources = snapshot.ResourcesForStorageLayer(storageLayerId).ToArray();
        var rasters = resources.Where(static resource => resource.Type == MetadataV2ObjectType.RasterDataset).ToArray();
        if (rasters.Length > 0)
        {
            return rasters;
        }

        return pinned is null ? resources : [pinned];
    }

    private static MetadataV2Service[] PublishingServices(
        MetadataV2GraphSnapshot snapshot, MetadataV2Object resource, ImageServerV2Lookups.ResolvedImageLayer? pinned)
    {
        var services = snapshot.Graph.Publications
            .Where(pub => string.Equals(pub.ResourceId, resource.Metadata.Id, StringComparison.Ordinal))
            .Select(pub => snapshot.Index.ServicesById.GetValueOrDefault(pub.ServiceId))
            .OfType<MetadataV2Service>()
            .Distinct()
            .ToArray();
        return services.Length == 0 && pinned is { } pinnedLayer &&
            string.Equals(pinnedLayer.Resource?.Metadata.Id, resource.Metadata.Id, StringComparison.Ordinal) &&
            snapshot.Index.ServicesById.TryGetValue(pinnedLayer.Publication.ServiceId, out var pinnedService)
                ? [pinnedService]
                : services;
    }

    private static async Task<IResult?> AuthorizeThroughAnyServiceAsync(
        HttpContext context,
        (MetadataV2Object Resource, MetadataV2Service[] Services) target,
        CancellationToken cancellationToken)
    {
        var (resource, services) = target;
        if (services.Length == 0)
        {
            if (!TenantScopeHelpers.IsTenantVisible(context, resource, service: null))
            {
                return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
            }

            return await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, AuthorizationOperation.Query, service: null, cancellationToken).ConfigureAwait(false);
        }

        IResult? lastDenied = null;
        foreach (var service in services)
        {
            if (!TenantScopeHelpers.IsTenantVisible(context, resource, service))
            {
                lastDenied ??= StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
                continue;
            }

            var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
            if (accessError is null)
            {
                return null;
            }

            lastDenied = accessError;
        }

        return lastDenied ?? StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
    }

    public static bool IsMasked(ImmutableArray<string> maskedFields, string field)
        => !maskedFields.IsDefaultOrEmpty && maskedFields.Contains(field, StringComparer.OrdinalIgnoreCase);

    public static void ValidateMosaicAndTime(
        DateTimeOffset? time,
        DateTimeOffset? timeStart,
        ImageServerMosaicRule mosaicRule,
        ImmutableArray<string> maskedFields)
    {
        if (maskedFields.IsDefaultOrEmpty)
        {
            return;
        }

        if (mosaicRule.Method == MosaicMethod.LockRaster &&
            mosaicRule.LockRasterIds is { Length: > 0 } &&
            IsMasked(maskedFields, "OBJECTID"))
        {
            throw MaskedFieldReference();
        }

        var orderBy = new List<ImageServerCatalogOrderBy>(2);
        var canonicalSortField = mosaicRule.ResolveCanonicalSortField();
        if (!string.IsNullOrWhiteSpace(canonicalSortField))
        {
            orderBy.Add(new ImageServerCatalogOrderBy(canonicalSortField, !mosaicRule.Ascending));
        }

        if (!string.IsNullOrWhiteSpace(mosaicRule.SortField) &&
            !string.Equals(mosaicRule.SortField, canonicalSortField, StringComparison.OrdinalIgnoreCase))
        {
            orderBy.Add(new ImageServerCatalogOrderBy(mosaicRule.SortField, !mosaicRule.Ascending));
        }

        Validate(new ImageServerCatalogQuery
        {
            Time = time,
            TimeStart = timeStart,
            OrderBy = orderBy
        }, maskedFields);
    }

    public static async Task<IResult?> ValidateMosaicAndTimeAsync(
        HttpContext context,
        MetadataV2Object? resource,
        (DateTimeOffset? Time, DateTimeOffset? TimeStart, ImageServerMosaicRule MosaicRule) filter,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var maskedFields = await TryResolveMasksAsync(context, resource, cancellationToken).ConfigureAwait(false);
            ValidateMosaicAndTime(filter.Time, filter.TimeStart, filter.MosaicRule, maskedFields);
            return null;
        }
        catch (ImageServerCatalogFilterException)
        {
            return StandardErrorHelpers.CreateBadRequest(context, errorMessage);
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
    }

    public static void Validate(ImageServerCatalogQuery query, ImmutableArray<string> maskedFields)
    {
        try
        {
            FeatureQuerySecurity.Validate(new FeatureQuery
            {
                Where = query.Where,
                OrderBy = query.OrderBy.Select(clause => clause.Descending
                    ? OrderByClause.Desc(clause.Field)
                    : OrderByClause.Asc(clause.Field)).ToImmutableArray(),
                TemporalFilter = query.Time.HasValue || query.TimeStart.HasValue
                    ? new TemporalFilter { PropertyName = "AcquisitionDate", PropertyType = TemporalPropertyType.DateTime }
                    : null,
                EnforcedMaskedFields = maskedFields
            });
        }
        catch (ArgumentException)
        {
            throw MaskedFieldReference();
        }

        if ((query.ReturnIdsOnly || query.ObjectIds is { Count: > 0 }) && IsMasked(maskedFields, "OBJECTID"))
        {
            throw MaskedFieldReference();
        }

        ThrowIfWhereNamesMaskedCatalogField(query.Where, maskedFields);
    }

    // The catalog filter resolves padded and alias spellings of a field, so masks are compared
    // on the canonical field each reference resolves to.
    private static void ThrowIfWhereNamesMaskedCatalogField(string? where, ImmutableArray<string> maskedFields)
    {
        if (maskedFields.IsDefaultOrEmpty || string.IsNullOrWhiteSpace(where))
        {
            return;
        }

        FilterExpression expression;
        try
        {
            expression = new GeoServicesSqlParser().Parse(where);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return;
        }

        var maskedCanonicalFields = maskedFields
            .Select(field => ImageServerCatalogFields.ResolveCanonicalName(field) ?? field)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (FeatureQuerySecurity.CollectFieldReferences(expression).Any(reference =>
                ImageServerCatalogFields.ResolveCanonicalName(reference) is { } canonical &&
                maskedCanonicalFields.Contains(canonical)))
        {
            throw MaskedFieldReference();
        }
    }

    private static ImageServerCatalogFilterException MaskedFieldReference()
        => new("Query references a masked catalog field.");
}
