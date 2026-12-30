// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed class SourceBackedRelationshipStore(
    IRelationshipStore managedStore,
    IMetadataV2GraphProvider? metadata,
    FeatureProviderQueryRouter? router,
    IFilterExpressionService? filters,
    IFieldMaskSource? fieldMasks = null) : IRelationshipStore
{
    public async Task<QueryResult<Feature>> QueryRelatedAsync(int layerId, RelatedQuery query, CancellationToken cancellationToken = default)
    {
        if (metadata is null || router is null)
        {
            return await managedStore.QueryRelatedAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        }

        // Resolve both sides from one snapshot so a concurrent catalog change cannot pair an
        // origin from one graph version with a destination from another.
        var snapshot = await metadata.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var origin = FindMapping(snapshot, layerId);
        var destination = query.RelatedLayerId is int relatedId ? FindMapping(snapshot, relatedId) : null;
        if (origin?.Mapping.IsSourceBacked != true && destination?.Mapping.IsSourceBacked != true)
        {
            return await managedStore.QueryRelatedAsync(layerId, query, cancellationToken).ConfigureAwait(false);
        }

        if (origin is null || destination is null)
        {
            throw new InvalidOperationException("Both relationship resources must resolve to storage bindings.");
        }

        var originReader = await ResolveReaderAsync(snapshot, origin, layerId, cancellationToken).ConfigureAwait(false);
        var destinationReader = await ResolveReaderAsync(snapshot, destination, query.RelatedLayerId!.Value, cancellationToken).ConfigureAwait(false);
        // PostgreSQL supports native filters; other providers translate canonical WHERE.
        // GeoServices supplies both forms, so discard its native form only when equivalent.
        if (!string.IsNullOrWhiteSpace(query.Where) &&
            (destinationReader.IsPostgres && query.SqlFilter is null ||
             !destinationReader.IsPostgres && query.SqlFilter is not null))
        {
            if (filters is null)
            {
                throw new ArgumentException("Related query filter translation is unavailable.");
            }

            var parsed = filters.Parse(FilterLanguage.GeoServicesSql, query.Where);
            if (!parsed.IsSuccess || parsed.Expression is null)
            {
                throw new ArgumentException("Invalid related query filter.");
            }

            var translated = filters.Translate(parsed.Expression, destination.Resource);
            if (!translated.IsSuccess || translated.SqlFilter is null)
            {
                throw new ArgumentException("Unsupported related query filter.");
            }

            if (destinationReader.IsPostgres)
            {
                query = query with { SqlFilter = translated.SqlFilter };
            }
            else if (query.SqlFilter!.Sql == translated.SqlFilter.Sql &&
                query.SqlFilter.Parameters.SequenceEqual(translated.SqlFilter.Parameters))
            {
                query = query with { SqlFilter = null };
            }
        }

        RejectHiddenJoinKey(origin.Resource, query.OriginForeignKeyField);
        RejectHiddenJoinKey(destination.Resource, query.DestinationForeignKeyField);
        var (originMasks, _) = await ResolveMasksAsync(origin.Resource, cancellationToken).ConfigureAwait(false);
        var (destinationMasks, destinationValidationMasks) = await ResolveMasksAsync(destination.Resource, cancellationToken).ConfigureAwait(false);
        FeatureQuerySecurity.Validate(new FeatureQuery
        {
            Where = query.Where,
            SqlFilter = query.SqlFilter,
            OutFields = query.OutFields,
            OrderBy = query.OrderBy,
            EnforcedMaskedFields = destinationValidationMasks
        });
        return await QueryReadersAsync(originReader.Reader, destinationReader.Reader, layerId, query, cancellationToken,
            originMasks, destinationMasks, SelectJoin(destinationReader.IsPostgres, destination.Resource, query)).ConfigureAwait(false);
    }

    internal enum RelationshipJoin
    {
        CanonicalWhere,
        PostgresText,
        PostgresNumeric,
    }

    private static RelationshipJoin SelectJoin(bool isPostgres, MetadataV2Object destination, RelatedQuery query)
    {
        if (!isPostgres)
        {
            return RelationshipJoin.CanonicalWhere;
        }

        var key = destination.SchemaFields.FirstOrDefault(field =>
            field.Name.Equals(query.DestinationForeignKeyField, StringComparison.OrdinalIgnoreCase));
        return key is not null && FeatureFigureRules.IsNumeric(key.Type)
            ? RelationshipJoin.PostgresNumeric
            : RelationshipJoin.PostgresText;
    }

    private async Task<(ImmutableArray<string>? LogicalMasks, ImmutableArray<string>? ValidationMasks)> ResolveMasksAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        var policyMasks = fieldMasks is null
            ? ImmutableArray<string>.Empty
            : await fieldMasks.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
        var validationMasks = LayerReadSecurityResolver.UnionHiddenSchemaFields(resource, policyMasks);
        var hidden = resource.HiddenSchemaFieldNames();
        if (fieldMasks is null && validationMasks.IsDefaultOrEmpty)
        {
            return (null, null);
        }

        if (hidden.Count == 0)
        {
            return (policyMasks, validationMasks);
        }

        var logical = new HashSet<string>(policyMasks, StringComparer.OrdinalIgnoreCase);
        logical.UnionWith(hidden);
        return (logical.ToImmutableArray(), validationMasks);
    }

    private static void RejectHiddenJoinKey(MetadataV2Object resource, string? fieldName)
    {
        if (resource.IsHiddenSchemaField(fieldName))
        {
            throw new MaskedFieldReferenceException(UnknownFilterFieldException.ForProperty(fieldName!).Message)
            {
                Surface = "relationship key"
            };
        }
    }

    private static BoundResource? FindMapping(MetadataV2GraphSnapshot snapshot, int layerId)
    {
        if (!snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(layerId, out var binding) ||
            !snapshot.Index.ResourcesById.TryGetValue(binding.ResourceId, out var resource))
        {
            return null;
        }

        return new BoundResource(resource, binding, FeatureStorageMapping.FromMetadata(resource, binding));
    }

    private async Task<(IFeatureReader Reader, bool IsPostgres)> ResolveReaderAsync(MetadataV2GraphSnapshot snapshot, BoundResource resource, int layerId, CancellationToken cancellationToken)
    {
        // The lookup yields an empty sequence for a resource without publications.
        var publication = snapshot.Index.PublicationsByResource[resource.Resource.Metadata.Id]
            .FirstOrDefault(candidate => snapshot.ResolveStorageBinding(candidate)?.Metadata.Id == resource.Binding.Metadata.Id)
            ?? throw new InvalidOperationException("Relationship storage binding has no publication.");
        if (!snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
        {
            throw new InvalidOperationException("Relationship publication has no service.");
        }

        var binding = await router!.ResolveBindingAsync(snapshot, service, resource.Resource, publication, layerId,
            FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        return (FeatureProviderQueryRouter.CreateReader(binding with { NamedLayer = null }), DataProviderNames.Normalize(binding.Provider.ProviderName) == DataProviderNames.Postgis);
    }

    [RequiresPublishedLayerScope]
    internal static async Task<QueryResult<Feature>> QueryReadersAsync(
        IFeatureReader originReader,
        IFeatureReader destinationReader,
        int layerId,
        RelatedQuery query,
        CancellationToken cancellationToken,
        ImmutableArray<string>? originMasks = null,
        ImmutableArray<string>? destinationMasks = null,
        RelationshipJoin joinKind = RelationshipJoin.CanonicalWhere)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query.OriginForeignKeyField);
        ArgumentException.ThrowIfNullOrWhiteSpace(query.DestinationForeignKeyField);
        if (query.RelatedLayerId is not int relatedLayerId ||
            !FeatureQueryBuilder.IsValidFieldName(query.OriginForeignKeyField) ||
            !FeatureQueryBuilder.IsValidFieldName(query.DestinationForeignKeyField))
        {
            throw new ArgumentException("Invalid relationship fields or related layer id.");
        }

        if (query.ObjectIds.Length == 0)
        {
            return QueryResult<Feature>.Empty();
        }

        // Validate caller predicates, ordering, and projection against the full mask set before
        // allowing a join key through the internal projection. Only relationship matching gets access.
        FeatureQuerySecurity.Validate(new FeatureQuery
        {
            Where = query.Where,
            SqlFilter = query.SqlFilter,
            OutFields = query.OutFields,
            OrderBy = query.OrderBy,
            EnforcedMaskedFields = destinationMasks
        });

        // The origin reader enforces the origin layer's row visibility, so a hidden origin row
        // never contributes a join key.
        var origins = await originReader.QueryAsync(layerId, new FeatureQuery
        {
            ObjectIds = query.ObjectIds.ToImmutableArray(),
            OutFields = [query.OriginForeignKeyField],
            EnforcedMaskedFields = InternalJoinMasks(originMasks, query.OriginForeignKeyField)
        }, cancellationToken).ConfigureAwait(false);
        var idsByKey = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        var literalsByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var origin in origins.Items)
        {
            if (!TryKey(origin, query.OriginForeignKeyField, out var key, out var value) ||
                !TryNormalizeKey(ref key, joinKind))
            {
                continue;
            }

            if (!idsByKey.TryGetValue(key, out var ids))
            {
                ids = [];
                idsByKey[key] = ids;
                literalsByKey[key] = FormatJoinLiteral(value!, key);
            }

            ids.Add(origin.Id);
        }

        if (idsByKey.Count == 0)
        {
            return QueryResult<Feature>.Empty();
        }

        var joinWhere = $"\"{query.DestinationForeignKeyField}\" IN ({string.Join(",", literalsByKey.Values)})";
        SqlFragment? sqlFilter = null;
        if (joinKind != RelationshipJoin.CanonicalWhere || query.SqlFilter is not null)
        {
            var parameters = idsByKey.Keys.Cast<object?>().ToArray();
            var cast = joinKind == RelationshipJoin.PostgresNumeric ? "::numeric" : string.Empty;
            var placeholders = Enumerable.Range(0, parameters.Length).Select(index => "@p" + index.ToString(CultureInfo.InvariantCulture) + cast);
            var join = new SqlFragment($"(attributes->>'{query.DestinationForeignKeyField}'){cast} IN ({string.Join(",", placeholders)})", parameters);
            sqlFilter = SqlFragmentHelpers.CombineSqlFilters(query.SqlFilter, join);
        }
        var outFields = query.OutFields;
        var addJoinField = outFields is { IsDefaultOrEmpty: false } projection &&
            !projection.Contains(query.DestinationForeignKeyField, StringComparer.OrdinalIgnoreCase);
        var removeJoinField = addJoinField || destinationMasks is { IsDefaultOrEmpty: false } masks &&
            masks.Contains(query.DestinationForeignKeyField, StringComparer.OrdinalIgnoreCase);
        if (addJoinField)
        {
            outFields = outFields!.Value.Add(query.DestinationForeignKeyField);
        }

        using var relatedFilterScope = LayerDefinitionFilterScope.NameOrKeep(query.RelatedPublication);
        var children = await destinationReader.QueryAsync(relatedLayerId, new FeatureQuery
        {
            Where = string.IsNullOrWhiteSpace(query.Where) ? joinWhere : $"({query.Where}) AND ({joinWhere})",
            SqlFilter = sqlFilter,
            EnforcedMaskedFields = InternalJoinMasks(destinationMasks, query.DestinationForeignKeyField),
            OutFields = outFields,
            OrderBy = query.OrderBy,
            Limit = RelatedQuery.ProbeLimit(query.Limit),
            Offset = query.Offset
        }, cancellationToken).ConfigureAwait(false);
        var matched = ImmutableArray.CreateBuilder<Feature>(children.Items.Length);
        var joinFieldToRemove = removeJoinField ? query.DestinationForeignKeyField : null;
        foreach (var child in children.Items)
        {
            if (!TryKey(child, query.DestinationForeignKeyField, out var key, out _) ||
                !TryNormalizeKey(ref key, joinKind) ||
                !idsByKey.TryGetValue(key, out var ids))
            {
                continue;
            }

            var attributes = StripWithheldAttributes(child.Attributes, joinFieldToRemove, destinationMasks);

            matched.Add(child with { Attributes = attributes.SetItem(RelatedQuery.OriginObjectIdsAttribute, ids.ToArray()) });
        }

        return RelatedQuery.ApplyProbeWindow(query.Limit, matched.ToImmutable(), children.HasMoreResults);
    }

    private static ImmutableDictionary<string, object?> StripWithheldAttributes(
        ImmutableDictionary<string, object?> attributes,
        string? joinFieldToRemove,
        ImmutableArray<string>? maskedFields)
    {
        if (!string.IsNullOrEmpty(joinFieldToRemove))
        {
            attributes = attributes.RemoveRange(attributes.Keys.Where(name =>
                name.Equals(joinFieldToRemove, StringComparison.OrdinalIgnoreCase)));
        }

        if (maskedFields is { IsDefaultOrEmpty: false } masks)
        {
            var masked = masks.ToHashSet(StringComparer.OrdinalIgnoreCase);
            attributes = attributes.RemoveRange(attributes.Keys.Where(masked.Contains));
        }

        return attributes;
    }

    private static ImmutableArray<string>? InternalJoinMasks(ImmutableArray<string>? masks, string key)
        => masks is { } resolved && !resolved.IsDefault
            ? resolved.Where(field => !field.Equals(key, StringComparison.OrdinalIgnoreCase)).ToImmutableArray()
            : masks;

    private static string FormatJoinLiteral(object value, string key)
        => value switch
        {
            bool boolean => boolean ? "TRUE" : "FALSE",
            byte or sbyte or short or ushort or int or uint or long or ulong or decimal => key,
            float number when float.IsFinite(number) => number.ToString("R", CultureInfo.InvariantCulture),
            double number when double.IsFinite(number) => number.ToString("R", CultureInfo.InvariantCulture),
            _ => "'" + key.Replace("'", "''", StringComparison.Ordinal) + "'"
        };

    private static bool TryKey(Feature feature, string field, out string key, out object? value)
    {
        value = feature.Attributes.FirstOrDefault(attribute => attribute.Key.Equals(field, StringComparison.OrdinalIgnoreCase)).Value;
        key = value is bool boolean
            ? (boolean ? "true" : "false")
            : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return value is not null;
    }

    // Numeric columns keep their scale in text (5.00) but reach the attributes as 5, so both sides
    // of a numeric join use one spelling. A key that is not a number cannot match a numeric column.
    private static bool TryNormalizeKey(ref string key, RelationshipJoin joinKind)
    {
        if (joinKind != RelationshipJoin.PostgresNumeric)
        {
            return true;
        }

        if (!double.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            return false;
        }

        if (key.Contains('E', StringComparison.OrdinalIgnoreCase) &&
            decimal.TryParse(key, NumberStyles.Float, CultureInfo.InvariantCulture, out var expanded))
        {
            key = expanded.ToString(CultureInfo.InvariantCulture);
        }

        if (key.Contains('.', StringComparison.Ordinal) && !key.Contains('E', StringComparison.OrdinalIgnoreCase))
        {
            key = number == 0 ? "0" : key.TrimEnd('0').TrimEnd('.');
        }

        return true;
    }

    private sealed record BoundResource(MetadataV2Object Resource, MetadataV2StorageBinding Binding, FeatureStorageMapping Mapping);
}
