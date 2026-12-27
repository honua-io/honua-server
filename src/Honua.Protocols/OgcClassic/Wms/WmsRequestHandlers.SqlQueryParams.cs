// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

internal static partial class WmsRequestHandlers
{
    private static (SqlQueryParameterValues?[]? Parameters, IResult? Error) TryResolveWmsLayerSqlQueryParameters(
        HttpContext context,
        IQueryCollection query,
        WmsLayer[] layers)
    {
        var rawViewParams = GetQueryValue(query, "VIEWPARAMS");
        var resolved = new SqlQueryParameterValues?[layers.Length];
        var anyBound = false;

        for (var i = 0; i < layers.Length; i++)
        {
            var binding = layers[i].Snapshot.ResolveStorageBinding(layers[i].Publication);
            var resolution = SqlQueryRequestParameters.ResolveViewParams(binding, rawViewParams);
            if (!resolution.IsValid)
            {
                return (null, CreateWmsServiceException(
                    context,
                    "InvalidParameterValue",
                    resolution.ErrorMessage ?? "Invalid VIEWPARAMS parameter."));
            }

            resolved[i] = resolution.Parameters;
            anyBound |= resolution.Parameters is not null;
        }

        return (anyBound ? resolved : null, null);
    }

    private static (Dictionary<string, SqlQueryParameterValues?>? ByPublicationId, IResult? Error)
        TryResolveWmsFeatureInfoSqlQueryParameters(
            HttpContext context,
            IQueryCollection query,
            WmsLayer[] queryLayers)
    {
        var (layerParameters, error) = TryResolveWmsLayerSqlQueryParameters(context, query, queryLayers);
        if (error is not null || layerParameters is null)
        {
            return (null, error);
        }

        var byPublicationId = new Dictionary<string, SqlQueryParameterValues?>(StringComparer.Ordinal);
        for (var i = 0; i < queryLayers.Length; i++)
        {
            if (layerParameters[i] is { } parameters)
            {
                byPublicationId.TryAdd(queryLayers[i].Publication.Metadata.Id, parameters);
            }
        }

        return (byPublicationId, null);
    }

    private static SqlQueryParameterValues? FindSqlQueryParameters(
        Dictionary<string, SqlQueryParameterValues?>? byPublicationId,
        string publicationId)
        => byPublicationId is not null && byPublicationId.TryGetValue(publicationId, out var parameters)
            ? parameters
            : null;

    private static FeatureQuery ApplyLayerSqlQueryParameters(
        FeatureQuery query,
        SqlQueryParameterValues?[]? layerParameters,
        int index)
        => layerParameters?[index] is { } parameters
            ? query with { SqlQueryParameters = parameters }
            : query;
}
