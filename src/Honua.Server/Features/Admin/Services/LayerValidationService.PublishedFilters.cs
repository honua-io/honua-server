// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Admin.Models;
using PermanentFilterLanguages = Honua.Core.Features.Metadata.Domain.V2.MetadataV2PermanentFilterLanguages;

namespace Honua.Server.Features.Admin.Services;

internal sealed partial class LayerValidationService
{
    internal const string PublishedLayerPermanentFilterCheckCode = "published-layer-permanent-filter";

    private static readonly string SupportedFilterLanguages =
        $"{PermanentFilterLanguages.GeoServicesSql}, {PermanentFilterLanguages.Cql2Text}, {PermanentFilterLanguages.Cql2Json}";

    private void ValidatePublishedLayerPermanentFilters(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        List<LayerValidationCheck> checks)
    {
        foreach (var publication in snapshot.Index.PublicationsByResource[resource.Metadata.Id]
            .Where(candidate => snapshot.IsRoutable(candidate)
                && !string.IsNullOrWhiteSpace(candidate.PermanentFilter?.Expression))
            .OrderBy(static candidate => candidate.Metadata.Id, StringComparer.Ordinal))
        {
            checks.Add(EvaluatePublishedLayerPermanentFilter(resource, publication));
        }
    }

    private LayerValidationCheck EvaluatePublishedLayerPermanentFilter(
        MetadataV2Object resource,
        MetadataV2Layer publication)
    {
        var filter = publication.PermanentFilter!;
        var publicationId = publication.Metadata.Id;
        if (PermanentFilterLanguages.Resolve(filter.Language) is not { } filterLanguage)
        {
            return Error(
                PublishedLayerPermanentFilterCheckCode,
                $"Saved permanent filter for published layer '{publicationId}' uses an unsupported language.",
                SupportedFilterLanguages,
                filter.Language);
        }

        var errorMessage = ValidatePublishedFilterExpression(resource, filterLanguage, filter.Expression);
        if (errorMessage is not null)
        {
            return Error(
                PublishedLayerPermanentFilterCheckCode,
                $"Saved permanent filter for published layer '{publicationId}' is invalid.",
                filter.Expression,
                errorMessage);
        }

        return Pass(
            PublishedLayerPermanentFilterCheckCode,
            $"Saved permanent filter for published layer '{publicationId}' is valid.",
            filter.Expression,
            filter.Language);
    }

    private string? ValidatePublishedFilterExpression(
        MetadataV2Object resource,
        FilterLanguage filterLanguage,
        string expression)
    {
        var parse = filterExpressionService.ParseAndNormalize(filterLanguage, expression, resource);
        if (!parse.IsSuccess || parse.Expression is null)
        {
            return parse.ErrorMessage ?? "Invalid filter.";
        }

        var translation = filterExpressionService.Translate(parse.Expression, resource);
        return translation.IsSuccess ? null : translation.ErrorMessage ?? "Invalid filter.";
    }
}
