// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Api.Features;

internal static class OgcFeaturesUtilities
{
    private const string TokenQueryParameter = "token";

    public static class AllowedQueryParameters
    {
        public static readonly FrozenSet<string> Metadata =
            new[] { "f", TokenQueryParameter }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public static readonly FrozenSet<string> Items = new[]
            {
                "f",
                "bbox",
                "bbox-crs",
                "crs",
                "datetime",
                "limit",
                "offset",
                "cursor",
                "ids",
                "properties",
                "sortby",
                "filter",
                "filter-lang",
                "filter-crs",
                TokenQueryParameter
            }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public static readonly FrozenSet<string> Item = new[]
            {
                "f",
                "crs",
                TokenQueryParameter
            }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public static readonly FrozenSet<string> OpenApi =
            new[] { "f", TokenQueryParameter }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public static readonly FrozenSet<string> Transactions =
            new[] { TokenQueryParameter }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public static readonly FrozenSet<string> Aggregate = new[]
            {
                "bbox",
                "bbox-crs",
                "datetime",
                "filter",
                "filter-lang",
                "filter-crs",
                TokenQueryParameter
            }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

        public static readonly FrozenSet<string> H3 = new[]
            {
                "resolution",
                TokenQueryParameter
            }
            .ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public static readonly ImmutableArray<FormatOption> FeatureFormats = ImmutableArray.Create(
        new FormatOption("geojson", MediaTypes.GeoJson, "GeoJSON"),
        new FormatOption("json", MediaTypes.Json, "JSON"),
        new FormatOption("gml", MediaTypes.Gml, "GML"),
        new FormatOption("csv", MediaTypes.Csv, "CSV"),
        new FormatOption("html", MediaTypes.Html, "HTML"));

    // CRS constants
    public const string Crs84Uri = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    public const string Crs84hUri = "http://www.opengis.net/def/crs/OGC/0/CRS84h";
    public const string Epsg4326Uri = "http://www.opengis.net/def/crs/EPSG/0/4326";
    public const string Epsg3857Uri = "http://www.opengis.net/def/crs/EPSG/0/3857";
    public const string WfsNamespace = "http://www.opengis.net/wfs/2.0";
    public const string GmlNamespace = "http://www.opengis.net/gml/3.2";
    public const string AppNamespace = "https://honua.io/gml/ogcapi-features/1.0";
    public const string XsiNamespace = "http://www.w3.org/2001/XMLSchema-instance";
    public const string AtomNamespace = "http://www.w3.org/2005/Atom";
    public const string GmlApplicationSchemaPath = "/ogc/features/schemas/honua-ogcapi-features.xsd";

    private static readonly ImmutableArray<string> _defaultCrsIdentifiers =
        ImmutableArray.Create(Crs84Uri, Epsg4326Uri, Epsg3857Uri);

    public static string BuildGmlApplicationSchemaUrl(string baseUrl)
        => string.Concat(baseUrl, GmlApplicationSchemaPath);

    public static async Task<IReadOnlyDictionary<string, CrsDefinition>> GetSupportedCrsDefinitionsAsync(
        MetadataV2Object resource,
        ICrsRegistry crsRegistry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(crsRegistry);

        var definitions = new Dictionary<string, CrsDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var crsIdentifier in _defaultCrsIdentifiers)
        {
            var definition = await crsRegistry.ResolveAsync(crsIdentifier, cancellationToken).ConfigureAwait(false);
            if (definition.HasValue)
            {
                definitions[definition.Value.Uri] = definition.Value;
            }
        }

        if (resource.Display?.HasZ == true && definitions.TryGetValue(Crs84Uri, out var crs84))
        {
            definitions[Crs84hUri] = crs84 with { Uri = Crs84hUri };
        }

        var srid = resource.ReadSrid();
        if (srid.HasValue)
        {
            var storageCrs = srid.Value.ToOgcCrs();
            var storageDefinition = await crsRegistry.ResolveAsync(storageCrs, cancellationToken).ConfigureAwait(false);
            if (storageDefinition.HasValue)
            {
                definitions[storageDefinition.Value.Uri] = storageDefinition.Value;
            }
        }

        return definitions;
    }

    public static async Task<ImmutableArray<string>> GetSupportedCrsUrisAsync(
        MetadataV2Object resource,
        ICrsRegistry crsRegistry,
        CancellationToken cancellationToken)
    {
        var definitions = await GetSupportedCrsDefinitionsAsync(resource, crsRegistry, cancellationToken).ConfigureAwait(false);
        return definitions.Keys
            .OrderBy(static uri => string.Equals(uri, Crs84Uri, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(static uri => uri, StringComparer.OrdinalIgnoreCase)
            .ToImmutableArray();
    }

    public static string NormalizeCrsUri(string crs)
    {
        var trimmed = crs.Trim();
        if (CrsIdentifier.IsCrs84h(trimmed))
        {
            return Crs84hUri;
        }

        return SpatialReferenceHelpers.TryParseCrsDefinition(trimmed, out var definition)
            ? definition.Uri
            : trimmed;
    }

    public static bool TryResolveCrs(
        string? crs,
        IReadOnlyDictionary<string, CrsDefinition> supportedCrs,
        out CrsDefinition definition,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            // BH7-008: Use TryGetValue to guard against a degraded CRS registry where
            // CRS84 was not successfully resolved at startup (PROJ misconfiguration,
            // transient registry error). The previous indexer access threw
            // KeyNotFoundException which propagated as a misleading HTTP 400.
            if (!supportedCrs.TryGetValue(Crs84Uri, out definition))
            {
                error = "Default CRS (CRS84) is not available for this collection.";
                return false;
            }

            error = null;
            return true;
        }

        var normalized = NormalizeCrsUri(crs);
        if (supportedCrs.TryGetValue(normalized, out definition))
        {
            error = null;
            return true;
        }

        definition = default;
        error = $"Unsupported CRS '{crs}'.";
        return false;
    }

    public static async ValueTask<(bool IsSuccess, CrsDefinition Definition, string? Error)> TryResolveCrsAsync(
        string? crs,
        IReadOnlyDictionary<string, CrsDefinition> supportedCrs,
        ICrsRegistry crsRegistry,
        CancellationToken cancellationToken)
    {
        _ = crsRegistry;
        _ = cancellationToken;

        if (TryResolveCrs(crs, supportedCrs, out var definition, out var error))
        {
            return (true, definition, null);
        }

        return (false, default, error ?? $"Unsupported CRS '{crs}'.");
    }

    public static bool IsSimpleQueryableField(MetadataV2Field field)
        => !field.Hidden && OgcQueryablesUtilities.IsSimpleQueryableField(field);

    public static BadRequest<string>? ValidateItemsQueryParameters(
        HttpRequest request,
        MetadataV2Object resource,
        OgcExposedFieldMapping exposedFields)
        => ValidateCollectionQueryParameters(
            request,
            resource,
            new CollectionQueryValidation(AllowedQueryParameters.Items, exposedFields, null));

    internal readonly record struct ItemsQueryValidationContext(
        OgcExposedFieldMapping ExposedFields,
        MetadataV2StorageBinding? StorageBinding);

    public static BadRequest<string>? ValidateItemsQueryParameters(
        HttpRequest request,
        MetadataV2Object resource,
        ItemsQueryValidationContext validation)
        => ValidateCollectionQueryParameters(
            request,
            resource,
            new CollectionQueryValidation(AllowedQueryParameters.Items, validation.ExposedFields, validation.StorageBinding));

    public static BadRequest<string>? ValidateItemQueryParameters(
        HttpRequest request,
        MetadataV2StorageBinding? storageBinding = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var allowed = new HashSet<string>(AllowedQueryParameters.Item, StringComparer.OrdinalIgnoreCase);
        foreach (var extra in SqlQueryRequestParameters.AllowedOgcQueryParameters(storageBinding, allowed))
        {
            allowed.Add(extra);
        }

        var validator = request.HttpContext.RequestServices.GetRequiredService<ICommonQueryValidator>();
        var error = QueryParameterValidationHelpers.GetValidationError(
            validator,
            request.Query.Keys.ToArray(),
            allowed);
        return error == null ? null : TypedResults.BadRequest(error);
    }

    public static BadRequest<string>? ValidateAggregateQueryParameters(
        HttpRequest request,
        MetadataV2Object resource)
        => ValidateCollectionQueryParameters(
            request,
            resource,
            new CollectionQueryValidation(AllowedQueryParameters.Aggregate, OgcExposedFieldMapping.For(resource), null));

    private readonly record struct CollectionQueryValidation(
        FrozenSet<string> OperationParameters,
        OgcExposedFieldMapping ExposedFields,
        MetadataV2StorageBinding? StorageBinding);

    private static BadRequest<string>? ValidateCollectionQueryParameters(
        HttpRequest request,
        MetadataV2Object resource,
        CollectionQueryValidation validation)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resource);

        var allowed = new HashSet<string>(validation.OperationParameters, StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            if (IsSimpleQueryableField(field) && !OgcExposedFieldMapping.IsComputed(field))
            {
                allowed.Add(validation.ExposedFields.ExposedNameOf(field));
            }
        }

        foreach (var extra in SqlQueryRequestParameters.AllowedOgcQueryParameters(validation.StorageBinding, allowed))
        {
            allowed.Add(extra);
        }

        var validator = request.HttpContext.RequestServices.GetRequiredService<ICommonQueryValidator>();
        var error = QueryParameterValidationHelpers.GetValidationError(
            validator,
            request.Query.Keys.ToArray(),
            allowed);
        return error == null ? null : TypedResults.BadRequest(error);
    }

    [RequiresPublishedLayerScope]
    public static Task<TemporalExtent?> BuildTemporalExtentAsync(
        MetadataV2Object resource,
        int layerIndex,
        IFeatureReader featureReader,
        CancellationToken cancellationToken)
        => OgcQueryablesUtilities.BuildTemporalExtentAsync(
            new OgcQueryablesUtilities.TemporalExtentRead
            {
                Resource = resource,
                LayerIndex = layerIndex,
                FeatureReader = featureReader
            },
            cancellationToken);

    // Resolves the start/end temporal field names + canonical types from a V2 resource.
    // Reads MetadataV2Object.Temporal for the configured field names and
    // looks up the field type in MetadataV2Object.SchemaFields. Returns
    // false when no start field is declared, the start field is not present in the schema,
    // or the schema field type is not a recognized temporal type.
    public static bool TryResolveTemporalFieldsV2(
        MetadataV2Object resource,
        out string? startFieldName,
        out TemporalPropertyType startPropertyType,
        out string? endFieldName,
        out TemporalPropertyType endPropertyType)
        => OgcQueryablesUtilities.TryResolveTemporalFieldsV2(
            resource, out startFieldName, out startPropertyType, out endFieldName, out endPropertyType);

    public static ImmutableArray<Link> BuildFeatureLinks(
        HttpRequest request,
        string collectionId,
        string featureId,
        string outputFormat,
        string? responseCrsUri = null)
        => OgcFeatureLinkTemplate.Create(request, new(collectionId, outputFormat, responseCrsUri)).Build(featureId);

    public static string BuildFeatureSelfUrl(
        HttpRequest request,
        string collectionId,
        string featureId)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(request);
        return $"{baseUrl}/ogc/features/collections/{Uri.EscapeDataString(collectionId)}/items/{Uri.EscapeDataString(featureId)}";
    }
}
