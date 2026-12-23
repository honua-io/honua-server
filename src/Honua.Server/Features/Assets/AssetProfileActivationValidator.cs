// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Server.Features.Assets;

// Activation inspects customer data without changing its columns or values.
internal sealed partial class AssetProfileActivationValidator(
    IFeatureReader features,
    FeatureProviderQueryRouter? providers = null,
    IFilterExpressionService? filters = null)
{
    // The feature filter grammar names fields bare, so only plain identifiers can be checked for nulls.
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*\\z")]
    private static partial Regex SimpleIdentifier();

    public async Task<IReadOnlyList<AssetFieldError>> ValidateAsync(
        FormTargetMetadataResolution target, AssetProfileFieldMap fields, CancellationToken cancellationToken)
    {
        var errors = WritableFieldErrors(target, fields).ToList();
        if (target.StorageLayerId is not { } layerId)
        {
            errors.Add(new AssetFieldError("layerId", "The layer has no queryable storage binding."));
            return errors;
        }

        var identity = fields.AssetId!;
        if (!SimpleIdentifier().IsMatch(identity))
        {
            errors.Add(new AssetFieldError("fields.assetId", "The asset ID field name must be a simple identifier (letters, digits, underscore)."));
            return errors;
        }

        var resolved = await ResolveReaderAsync(target, layerId, cancellationToken).ConfigureAwait(false);
        var nullQuery = resolved.UsesPostgresSqlFilter
            ? BuildPostgresNullCheckQuery(target.Resource, identity)
            : BuildCanonicalNullCheckQuery(identity);
        using var layerScope = LayerDefinitionFilterScope.Push(target.Publication);
        var nullCount = await resolved.Reader.CountAsync(layerId, nullQuery, cancellationToken).ConfigureAwait(false);
        if (nullCount > 0)
        {
            errors.Add(new AssetFieldError("fields.assetId", "Every asset must have a non-null stable ID before activation."));
        }

        var duplicates = await resolved.Reader.QueryStatisticsAsync(layerId, DuplicateQuery(identity), cancellationToken).ConfigureAwait(false);
        if (!duplicates.IsEmpty)
        {
            errors.Add(new AssetFieldError("fields.assetId", "Asset IDs must be unique before activation."));
        }

        return errors;
    }

    private readonly record struct ResolvedFeatureReader(IFeatureReader Reader, bool UsesPostgresSqlFilter);

    private async Task<ResolvedFeatureReader> ResolveReaderAsync(
        FormTargetMetadataResolution target, int layerId, CancellationToken cancellationToken)
    {
        if (providers is null || target is not
            {
                Snapshot: { } snapshot, Service: { } service, Publication: { } publication,
                Resource: { } resource
            })
        {
            return new ResolvedFeatureReader(features, UsesPostgresSqlFilter: true);
        }

        var binding = await providers.ResolveBindingAsync(
            snapshot, service, resource, publication, layerId, FeatureProviderReadOperation.Query, cancellationToken)
            .ConfigureAwait(false);
        var reader = binding.Provider is IBindableFeatureDataProvider bindable
            ? bindable.CreateReaderForBinding(binding)
            : binding.Provider.Reader;
        var providerName = DataProviderNames.Normalize(binding.Provider.ProviderName);
        var isPostgres = providerName is DataProviderNames.Postgis or DataProviderNames.PostgreSql;
        return new ResolvedFeatureReader(reader, isPostgres);
    }

    private FeatureQuery BuildPostgresNullCheckQuery(MetadataV2Object? resource, string identity)
    {
        var whereClause = $"{identity} IS NULL";
        if (filters is not null && resource is not null)
        {
            var parsed = filters.ParseAndNormalize(FilterLanguage.GeoServicesSql, whereClause, resource);
            if (parsed.IsSuccess && parsed.Expression is not null)
            {
                var translated = filters.Translate(parsed.Expression, resource);
                if (translated.IsSuccess && translated.SqlFilter is not null)
                {
                    return new FeatureQuery { SqlFilter = translated.SqlFilter, IncludeNullGeometry = true };
                }
            }
        }

        return BuildCanonicalNullCheckQuery(identity);
    }

    private static FeatureQuery BuildCanonicalNullCheckQuery(string identity)
        => new() { Where = $"{identity} IS NULL", IncludeNullGeometry = true };

    private static FeatureQuery DuplicateQuery(string identity) => new()
    {
        IncludeNullGeometry = true,
        GroupByFields = [identity],
        OutStatistics = [new StatisticDefinition
        {
            StatisticType = StatisticType.Count, OnStatisticField = identity, OutStatisticFieldName = "asset_count",
        }],
        Having = [new HavingCondition
        {
            StatisticType = StatisticType.Count, OnStatisticField = identity,
            Operator = HavingComparisonOperator.GreaterThan, Value = 1,
        }],
        Limit = 1,
    };

    private static IEnumerable<AssetFieldError> WritableFieldErrors(FormTargetMetadataResolution target, AssetProfileFieldMap fields)
    {
        (string Path, string? Name)[] mappings =
        [
            ("fields.condition", fields.Condition), ("fields.status", fields.Status),
            ("fields.lastInspected", fields.LastInspected), ("fields.lastServiced", fields.LastServiced),
        ];
        foreach (var (path, name) in mappings)
        {
            if (name is not null && target.Resource!.SchemaFields.Any(field => field.Name == name && !field.Editable))
            {
                yield return new AssetFieldError(path, $"Field '{name}' must be editable before activation.");
            }
        }
    }
}
