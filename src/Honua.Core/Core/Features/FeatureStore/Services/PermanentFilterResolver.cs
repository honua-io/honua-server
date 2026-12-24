// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using PermanentFilterLanguages = Honua.Core.Features.Metadata.Domain.V2.MetadataV2PermanentFilterLanguages;

namespace Honua.Core.Features.FeatureStore.Services;

internal static class PermanentFilterResolver
{
    [RequiresPublishedLayerScope]
    public static async Task<SqlFragment?> ResolveAsync(
        IMetadataV2GraphProvider? v2Provider,
        IFilterExpressionService? filterExpressionService,
        (int LayerId, MetadataV2Object? BoundResource) read,
        CancellationToken cancellationToken)
    {
        var resource = read.BoundResource;
        if (resource is null && v2Provider is not null)
        {
            var snapshot = await v2Provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            resource = snapshot.Index.ResourcesByStorageLayerId.GetValueOrDefault(read.LayerId);
        }

        return resource is null
            ? null
            : Resolve(
                await LayerReadSecurityTarget.ResolveAsync(v2Provider, resource, cancellationToken).ConfigureAwait(false),
                filterExpressionService);
    }

    public static SqlFragment? Resolve(
        MetadataV2Object resource,
        IFilterExpressionService? filterExpressionService)
        => Resolve(new LayerReadSecurityTarget(resource), filterExpressionService);

    public static SqlFragment? Resolve(
        LayerReadSecurityTarget target,
        IFilterExpressionService? filterExpressionService)
    {
        ArgumentNullException.ThrowIfNull(target.Resource);
        target.ValidateOwnership();
        if (filterExpressionService == null)
        {
            return null;
        }

        SqlFragment? combined = null;
        foreach (var filter in target.PermanentFilters())
        {
            combined = SqlFragmentHelpers.CombineSqlFilters(
                combined, TranslateFilter(filter, target.Resource, filterExpressionService));
        }

        return combined;
    }

    public static FilterExpression? ParseSavedExpression(
        MetadataV2Object resource,
        IFilterExpressionService? filterExpressionService)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return ParseSavedExpression(resource.PermanentFilter, resource, filterExpressionService);
    }

    public static FilterExpression? ParseSavedExpression(
        LayerReadSecurityTarget target,
        IFilterExpressionService? filterExpressionService)
    {
        ArgumentNullException.ThrowIfNull(target.Resource);
        target.ValidateOwnership();

        FilterExpression? combined = null;
        foreach (var filter in target.PermanentFilters())
        {
            var expression = ParseSavedExpression(filter, target.Resource, filterExpressionService)!;
            combined = combined is null ? expression : new BinaryExpression(combined, BinaryOperator.And, expression);
        }

        return combined;
    }

    private static SqlFragment? TranslateFilter(
        MetadataV2PermanentFilter? filter,
        MetadataV2Object resource,
        IFilterExpressionService filterExpressionService)
    {
        var expression = ParseSavedExpression(filter, resource, filterExpressionService);
        if (expression is null)
        {
            return null;
        }

        var translation = filterExpressionService.Translate(expression, resource);
        if (!translation.IsSuccess)
        {
            throw new InvalidOperationException(
                $"Saved permanent filter for resource '{resource.Metadata.Id}' failed SQL translation: {translation.ErrorMessage ?? "Invalid filter."}");
        }

        return translation.SqlFilter;
    }

    private static FilterExpression? ParseSavedExpression(
        MetadataV2PermanentFilter? filter,
        MetadataV2Object resource,
        IFilterExpressionService? filterExpressionService)
    {
        if (filter == null || string.IsNullOrWhiteSpace(filter.Expression))
        {
            return null;
        }

        if (filterExpressionService == null)
        {
            throw new InvalidOperationException(
                $"Saved permanent filter for resource '{resource.Metadata.Id}' cannot be evaluated.");
        }

        if (PermanentFilterLanguages.Resolve(filter.Language) is not { } language)
        {
            throw new InvalidOperationException(
                $"Saved permanent filter for resource '{resource.Metadata.Id}' uses unsupported language '{filter.Language}'.");
        }

        var parsed = filterExpressionService.ParseAndNormalize(language, filter.Expression, resource);
        if (!parsed.IsSuccess || parsed.Expression == null)
        {
            throw new InvalidOperationException(
                $"Saved permanent filter for resource '{resource.Metadata.Id}' is invalid.");
        }

        return parsed.Expression;
    }
}
