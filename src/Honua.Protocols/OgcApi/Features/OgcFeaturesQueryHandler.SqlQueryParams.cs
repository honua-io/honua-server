// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    internal sealed record OgcItemsSqlQueryTarget
    {
        public required MetadataV2Object Resource { get; init; }
        public required OgcExposedFieldMapping ExposedFields { get; init; }
        public MetadataV2StorageBinding? StorageBinding { get; init; }
    }

    internal static (SqlQueryParameterValues? Parameters, IResult? Error) ValidateAndResolveItemsSqlQueryParameters(
        HttpContext context,
        OgcItemsSqlQueryTarget target)
    {
        var validationError = OgcFeaturesUtilities.ValidateItemsQueryParameters(
            context.Request,
            target.Resource,
            new OgcFeaturesUtilities.ItemsQueryValidationContext(target.ExposedFields, target.StorageBinding));
        if (validationError is not null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, validationError.Value ?? "Invalid query parameters."));
        }

        var resolution = ResolveOgcSqlQueryParameters(context.Request, target);
        return resolution.IsValid
            ? (resolution.Parameters, null)
            : (null, StandardErrorHelpers.CreateBadRequest(
                context, resolution.ErrorMessage ?? "Invalid SQL query parameters."));
    }

    internal static IReadOnlySet<string>? ResolveAllowedOgcSqlQueryParameterNames(OgcItemsSqlQueryTarget target)
    {
        if (target.StorageBinding is not { StorageType: MetadataV2StorageType.SqlQuery })
        {
            return null;
        }

        var excludedBare = BuildExcludedBareParameters(target);
        return SqlQueryRequestParameters.AllowedOgcQueryParameters(target.StorageBinding, excludedBare)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static SqlQueryParameterResolution ResolveOgcSqlQueryParameters(
        HttpRequest request,
        OgcItemsSqlQueryTarget target)
    {
        if (target.StorageBinding is not { StorageType: MetadataV2StorageType.SqlQuery })
        {
            return new SqlQueryParameterResolution(null, null);
        }

        var excludedBare = BuildExcludedBareParameters(target);
        var (values, duplicateError) = ExtractSqlQueryDictionary(request.Query, target.StorageBinding, excludedBare);
        if (duplicateError is not null)
        {
            return new SqlQueryParameterResolution(null, duplicateError);
        }

        return SqlQueryRequestParameters.ResolveOgcQueryParameters(target.StorageBinding, values, excludedBare);
    }

    private static HashSet<string> BuildExcludedBareParameters(OgcItemsSqlQueryTarget target)
    {
        var excludedBare = new HashSet<string>(OgcFeaturesUtilities.AllowedQueryParameters.Items, StringComparer.OrdinalIgnoreCase);
        foreach (var field in target.Resource.SchemaFields)
        {
            if (OgcFeaturesUtilities.IsSimpleQueryableField(field) && !OgcExposedFieldMapping.IsComputed(field))
            {
                excludedBare.Add(target.ExposedFields.ExposedNameOf(field));
            }
        }

        return excludedBare;
    }

    internal static SqlQueryParameterResolution ResolveOgcItemSqlQueryParameters(
        HttpRequest request,
        MetadataV2StorageBinding? storageBinding)
    {
        if (storageBinding is not { StorageType: MetadataV2StorageType.SqlQuery })
        {
            return new SqlQueryParameterResolution(null, null);
        }

        var excludedBare = OgcFeaturesUtilities.AllowedQueryParameters.Item;
        var (values, duplicateError) = ExtractSqlQueryDictionary(request.Query, storageBinding, excludedBare);
        if (duplicateError is not null)
        {
            return new SqlQueryParameterResolution(null, duplicateError);
        }

        return SqlQueryRequestParameters.ResolveOgcQueryParameters(storageBinding, values, excludedBare);
    }

    private static (Dictionary<string, string?> Values, string? Error) ExtractSqlQueryDictionary(
        IQueryCollection query,
        MetadataV2StorageBinding storageBinding,
        IReadOnlySet<string> excludedBare)
    {
        var values = new Dictionary<string, string?>(query.Count, StringComparer.OrdinalIgnoreCase);
        var sqlParamKeys = SqlQueryRequestParameters.AllowedOgcQueryParameters(storageBinding, excludedBare)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query)
        {
            if (pair.Value.Count > 1 && sqlParamKeys.Contains(pair.Key))
            {
                return (values, $"Duplicate SQL query parameter '{pair.Key}' is not allowed.");
            }

            values[pair.Key] = pair.Value.FirstOrDefault();
        }

        return (values, null);
    }
}
