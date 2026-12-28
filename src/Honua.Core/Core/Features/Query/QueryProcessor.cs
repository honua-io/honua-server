// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Query;

public sealed class QueryProcessor : IQueryProcessor
{
    private readonly IFilterExpressionTranslator _filterTranslator;
    private readonly IFeatureReader _featureReader;
    private readonly IMetadataV2GraphProvider? _v2GraphProvider;
    private readonly ILogger<QueryProcessor> _logger;

    private const int StreamingThreshold = 200;
    private const int MaxReasonableLimit = 50000;
    private const int MaxReasonableOffset = 1000000;

    public QueryProcessor(
        IFilterExpressionTranslator filterTranslator,
        IFeatureReader featureReader,
        ILogger<QueryProcessor> logger,
        IMetadataV2GraphProvider? v2GraphProvider = null)
    {
        _filterTranslator = filterTranslator ?? throw new ArgumentNullException(nameof(filterTranslator));
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _v2GraphProvider = v2GraphProvider;
    }

    private static string FormatFieldNamesForError(IEnumerable<string> fieldNames)
        => string.Join(", ", fieldNames.Select(FormatFieldNameForError));

    private static string FormatFieldNameForError(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return "unnamed_field";
        }

        return IsSafeFieldIdentifier(fieldName)
            ? fieldName
            : fieldName.SanitizeFieldName();
    }

    private static bool IsSafeFieldIdentifier(string fieldName)
    {
        if (fieldName.Length > 63 || fieldName[0] is >= '0' and <= '9')
        {
            return false;
        }

        foreach (var character in fieldName)
        {
            var isAsciiLetter =
                (character is >= 'a' and <= 'z') ||
                (character is >= 'A' and <= 'Z');
            var isAsciiDigit = character is >= '0' and <= '9';

            if (!isAsciiLetter && !isAsciiDigit && character != '_')
            {
                return false;
            }
        }

        return true;
    }

    private static void AppendKeyPart(StringBuilder builder, string name, object? value)
    {
        builder.Append(name);
        builder.Append('=');
        AppendKeyValue(builder, value);
        builder.Append(';');
    }

    private static void AppendSequence<T>(StringBuilder builder, string name, IEnumerable<T>? values)
    {
        builder.Append(name);
        builder.Append("=[");
        if (values != null)
        {
            var first = true;
            foreach (var value in values)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                AppendKeyValue(builder, value);
                first = false;
            }
        }

        builder.Append("];");
    }

    private static void AppendImmutableArray<T>(StringBuilder builder, string name, ImmutableArray<T>? values)
    {
        if (!values.HasValue || values.Value.IsDefault)
        {
            AppendKeyPart(builder, name, null);
            return;
        }

        AppendSequence(builder, name, values.Value);
    }

    private static void AppendSpatialFilter(StringBuilder builder, SpatialFilter? spatialFilter)
    {
        builder.Append("SpatialFilter=");
        if (!spatialFilter.HasValue)
        {
            builder.Append("<null>;");
            return;
        }

        var value = spatialFilter.Value;
        builder.Append(value.SpatialRelationship);
        builder.Append('|');
        builder.Append(value.Srid?.ToString(CultureInfo.InvariantCulture) ?? "<null>");
        builder.Append('|');
        builder.Append(value.Distance?.ToString("R", CultureInfo.InvariantCulture) ?? "<null>");
        builder.Append('|');
        builder.Append(value.DistanceUnit);
        builder.Append('|');
        builder.Append(value.NearestCount?.ToString(CultureInfo.InvariantCulture) ?? "<null>");
        builder.Append('|');
        builder.Append(value.ReturnDistance);
        builder.Append('|');
        builder.Append(value.RelationPattern ?? "<null>");
        builder.Append('|');
        builder.Append(value.Geometry == null ? "<null>" : Convert.ToHexString(value.Geometry));
        builder.Append(';');
    }

    private static void AppendTemporalFilter(StringBuilder builder, TemporalFilter? temporalFilter)
    {
        builder.Append("TemporalFilter=");
        if (!temporalFilter.HasValue)
        {
            builder.Append("<null>;");
            return;
        }

        var value = temporalFilter.Value;
        builder.Append(value.PropertyName);
        builder.Append('|');
        builder.Append(value.PropertyType);
        builder.Append('|');
        // EndPropertyName changes the SQL predicate from instant filtering on
        // PropertyName alone to interval intersection over [PropertyName,
        // COALESCE(EndPropertyName, PropertyName)]. Two filters that differ
        // only by EndPropertyName produce different result sets, so it must
        // participate in the cache key (docs/gis/temporal-animation-api.md).
        builder.Append(value.EndPropertyName ?? "<null>");
        builder.Append('|');
        builder.Append(value.Start?.ToString("O", CultureInfo.InvariantCulture) ?? "<null>");
        builder.Append('|');
        builder.Append(value.End?.ToString("O", CultureInfo.InvariantCulture) ?? "<null>");
        builder.Append(';');
    }

    private static void AppendOrderBy(StringBuilder builder, ImmutableArray<OrderByClause>? orderBy)
    {
        builder.Append("OrderBy=[");
        if (orderBy.HasValue && !orderBy.Value.IsDefault)
        {
            var first = true;
            foreach (var clause in orderBy.Value)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                builder.Append(clause.Field);
                builder.Append(':');
                builder.Append(clause.Ascending);
                builder.Append(':');
                builder.Append(clause.FieldType?.ToString() ?? "<null>");
                first = false;
            }
        }

        builder.Append("];");
    }

    private static void AppendQueryCrs(StringBuilder builder, QueryCrs? outputCrs)
    {
        builder.Append("OutputCrs=");
        if (!outputCrs.HasValue)
        {
            builder.Append("<null>;");
            return;
        }

        var value = outputCrs.Value;
        builder.Append(value.Srid?.ToString(CultureInfo.InvariantCulture) ?? "<null>");
        builder.Append('|');
        builder.Append(value.AxisOrder?.ToString() ?? "<null>");
        builder.Append('|');
        builder.Append(value.Uri ?? "<null>");
        builder.Append(';');
    }

    private static void AppendAggregation(StringBuilder builder, QueryAggregation? aggregation)
    {
        builder.Append("Aggregation=");
        if (!aggregation.HasValue)
        {
            builder.Append("<null>;");
            return;
        }

        var value = aggregation.Value;
        builder.Append("Distinct:");
        builder.Append(value.Distinct);
        builder.Append("|Stats:[");
        if (value.Statistics.HasValue && !value.Statistics.Value.IsDefault)
        {
            var first = true;
            foreach (var statistic in value.Statistics.Value)
            {
                if (!first)
                {
                    builder.Append(',');
                }

                builder.Append(statistic.StatisticType);
                builder.Append(':');
                builder.Append(statistic.OnStatisticField);
                builder.Append(':');
                builder.Append(statistic.OutStatisticFieldName);
                builder.Append(':');
                builder.Append(statistic.FieldType?.ToString() ?? "<null>");
                first = false;
            }
        }

        builder.Append("]|GroupBy:");
        AppendImmutableArray(builder, nameof(value.GroupByFields), value.GroupByFields);
        builder.Append("Having:");
        AppendUnifiedFilter(builder, value.HavingFilter);
        builder.Append(';');
    }

    private static void AppendUnifiedFilter(StringBuilder builder, QueryFilter? filter)
    {
        if (!filter.HasValue)
        {
            builder.Append("<null>");
            return;
        }

        var value = filter.Value;
        var wrote = false;
        if (value.GetFilterExpression() is { } expression)
        {
            builder.Append("Expr:");
            AppendFilterExpression(builder, expression);
            wrote = true;
        }

        if (value.GetSqlFragment() is { } fragment)
        {
            if (wrote)
            {
                builder.Append('|');
            }

            builder.Append("Sql:");
            builder.Append(fragment.Sql);
            builder.Append('|');
            AppendSequence(builder, "Params", fragment.Parameters);
            wrote = true;
        }

        if (!wrote)
        {
            builder.Append("<empty>");
        }
    }

    private static void AppendFilterExpression(StringBuilder builder, FilterExpression? expression)
    {
        switch (expression)
        {
            case null:
                builder.Append("Null");
                break;

            case BinaryExpression binary:
                builder.Append("Bin(").Append(binary.Operator).Append(',');
                AppendFilterExpression(builder, binary.Left);
                builder.Append(',');
                AppendFilterExpression(builder, binary.Right);
                builder.Append(')');
                break;

            case UnaryExpression unary:
                builder.Append("Un(").Append(unary.Operator).Append(',');
                AppendFilterExpression(builder, unary.Operand);
                builder.Append(')');
                break;

            case PropertyReference property:
                builder.Append("Prop(").Append(property.PropertyName.Length).Append(':').Append(property.PropertyName).Append(')');
                break;

            case Literal literal:
                builder.Append("Lit(").Append(literal.Type).Append(':');
                AppendLiteralValue(builder, literal.Value);
                builder.Append(')');
                break;

            case SpatialPredicate spatial:
                builder.Append("Spatial(").Append(spatial.Operator).Append(",G:").Append(spatial.Geodesic).Append(',');
                AppendFilterExpression(builder, spatial.Left);
                builder.Append(',');
                AppendFilterExpression(builder, spatial.Right);
                builder.Append(')');
                break;

            case SpatialDistancePredicate distance:
                builder.Append("SpatialDist(").Append(distance.Operator)
                    .Append(",M:").Append(distance.DistanceInMeters)
                    .Append(",G:").Append(distance.Geodesic).Append(',');
                AppendFilterExpression(builder, distance.Left);
                builder.Append(',');
                AppendFilterExpression(builder, distance.Right);
                builder.Append(',');
                AppendFilterExpression(builder, distance.Distance);
                builder.Append(')');
                break;

            case TemporalPredicate temporal:
                builder.Append("Temporal(").Append(temporal.Operator).Append(',');
                AppendFilterExpression(builder, temporal.Left);
                builder.Append(',');
                AppendFilterExpression(builder, temporal.Right);
                builder.Append(')');
                break;

            case ArrayPredicate array:
                builder.Append("ArrayOp(").Append(array.Operator).Append(',');
                AppendFilterExpression(builder, array.Left);
                builder.Append(',');
                AppendFilterExpression(builder, array.Right);
                builder.Append(')');
                break;

            case GeometryLiteral geometry:
                builder.Append("Geom(").Append(geometry.Srid).Append(',')
                    .Append(geometry.OriginalFormat).Append(',');
                if (geometry.Wkb is { Length: > 0 })
                {
                    builder.Append(Convert.ToHexString(geometry.Wkb));
                }

                builder.Append(')');
                break;

            case IntervalLiteral interval:
                builder.Append("Interval(");
                AppendFilterExpression(builder, interval.Start);
                builder.Append(',');
                AppendFilterExpression(builder, interval.End);
                builder.Append(')');
                break;

            case FunctionCall function:
                builder.Append("Fn(").Append(function.FunctionName).Append('[');
                for (var i = 0; i < function.Arguments.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    AppendFilterExpression(builder, function.Arguments[i]);
                }

                builder.Append("])");
                break;

            case ArrayLiteral arrayLiteral:
                builder.Append("Arr([");
                for (var i = 0; i < arrayLiteral.Elements.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    AppendFilterExpression(builder, arrayLiteral.Elements[i]);
                }

                builder.Append("])");
                break;

            case ValueList valueList:
                builder.Append("List([");
                for (var i = 0; i < valueList.Values.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    AppendFilterExpression(builder, valueList.Values[i]);
                }

                builder.Append("])");
                break;

            default:
                builder.Append(expression.GetType().Name).Append(':').Append(expression);
                break;
        }
    }

    private static void AppendLiteralValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("<null>");
                break;
            case byte[] bytes:
                builder.Append("bytes:").Append(Convert.ToHexString(bytes));
                break;
            case DateTimeOffset dto:
                builder.Append("dto:").Append(dto.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTime dt:
                builder.Append("dt:").Append(dt.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateOnly d:
                builder.Append("d:").Append(d.ToString("O", CultureInfo.InvariantCulture));
                break;
            case TimeOnly t:
                builder.Append("t:").Append(t.ToString("O", CultureInfo.InvariantCulture));
                break;
            case IFormattable formattable:
                builder.Append(value.GetType().Name).Append(':').Append(formattable.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                builder.Append(value.GetType().Name).Append(':').Append(value);
                break;
        }
    }

    private static void AppendHints(StringBuilder builder, QueryHints? hints)
    {
        builder.Append("Hints=");
        if (!hints.HasValue)
        {
            builder.Append("<null>;");
            return;
        }

        var value = hints.Value;
        builder.Append("PreferStreaming:");
        AppendKeyValue(builder, value.PreferStreaming);
        builder.Append("|EnableCaching:");
        AppendKeyValue(builder, value.EnableCaching);
        builder.Append("|EstimatedResultSize:");
        AppendKeyValue(builder, value.EstimatedResultSize);
        builder.Append("|RequireExactCount:");
        AppendKeyValue(builder, value.RequireExactCount);
        builder.Append("|TimeoutMs:");
        AppendKeyValue(builder, value.TimeoutMs);
        builder.Append('|');
        AppendDictionary(builder, nameof(value.OptimizationHints), value.OptimizationHints);
    }

    private static void AppendDictionary(StringBuilder builder, string name, IReadOnlyDictionary<string, object>? values)
    {
        builder.Append(name);
        builder.Append("={");
        if (values != null)
        {
            var first = true;
            foreach (var pair in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!first)
                {
                    builder.Append(',');
                }

                AppendKeyValue(builder, pair.Key);
                builder.Append(':');
                AppendKeyValue(builder, pair.Value);
                first = false;
            }
        }

        builder.Append("};");
    }

    private static void AppendKeyValue(StringBuilder builder, object? value)
    {
        var formatted = FormatKeyValue(value);
        builder.Append(formatted.Length.ToString(CultureInfo.InvariantCulture));
        builder.Append(':');
        builder.Append(formatted);
    }

    private static string FormatKeyValue(object? value)
    {
        return value switch
        {
            null => "<null>",
            byte[] bytes => Convert.ToHexString(bytes),
            DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture) ?? string.Empty,
            _ => value.ToString() ?? string.Empty
        };
    }

    private static readonly HashSet<string> SystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        FieldNames.ObjectId,
        "object_id",
        "id",
        "created_at",
        "updated_at",
        "geometry"
    };

    private static bool IsSystemField(string fieldName) => SystemFields.Contains(fieldName);

    public QueryValidationResult ValidateQuery(UnifiedQuery query, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var warnings = new List<string>();
        Dictionary<string, MetadataV2Field>? availableFieldsCache = null;
        Dictionary<string, MetadataV2Field> GetAvailableFields() =>
            availableFieldsCache ??= BuildV2FieldIndex(resource);

        // Validate pagination
        if (query.Offset.HasValue && query.Offset.Value < 0)
        {
            return QueryValidationResult.Failure("Offset cannot be negative.");
        }

        if (query.Limit.HasValue && query.Limit.Value < 0)
        {
            return QueryValidationResult.Failure("Limit cannot be negative.");
        }

        var maxOffset = query.Hints?.MaxOffset ?? MaxReasonableOffset;
        if (query.Offset.HasValue && query.Offset.Value > maxOffset)
        {
            return QueryValidationResult.Failure($"Offset too large (maximum: {maxOffset}).");
        }

        if (query.Limit.HasValue && query.Limit.Value > MaxReasonableLimit)
        {
            warnings.Add($"Large limit requested ({query.Limit.Value}). Consider pagination.");
        }

        // Validate field selection
        if (query.OutFields?.IsDefaultOrEmpty == false)
        {
            var availableFields = GetAvailableFields();

            var invalidFields = query.OutFields.Value
                .Where(field => !availableFields.ContainsKey(field))
                .ToList();

            if (invalidFields.Count > 0)
            {
                return QueryValidationResult.Failure(
                    $"Unknown fields: {FormatFieldNamesForError(invalidFields)}");
            }
        }

        // Validate ordering fields
        if (query.OrderBy?.IsDefaultOrEmpty == false)
        {
            var availableFields = GetAvailableFields();

            var invalidOrderFields = query.OrderBy.Value
                .Where(order => !availableFields.ContainsKey(order.Field) &&
                               !IsSystemField(order.Field))
                .Select(order => order.Field)
                .ToList();

            if (invalidOrderFields.Count > 0)
            {
                return QueryValidationResult.Failure(
                    $"Unknown order by fields: {FormatFieldNamesForError(invalidOrderFields)}");
            }
        }

        // Validate spatial filter
        if (query.SpatialFilter.HasValue)
        {
            if (resource.Spatial?.GeometryType == MetadataV2GeometryType.None || resource.Spatial is null)
            {
                return QueryValidationResult.Failure("Spatial queries not supported on non-spatial layers.");
            }

            var spatialFilter = query.SpatialFilter.Value;
            if (spatialFilter.Distance.HasValue && spatialFilter.Distance.Value < 0)
            {
                return QueryValidationResult.Failure("Spatial filter distance cannot be negative.");
            }

            if (spatialFilter.NearestCount.HasValue && spatialFilter.NearestCount.Value <= 0)
            {
                return QueryValidationResult.Failure("Nearest neighbor count must be positive.");
            }
        }

        // Validate aggregation
        if (query.RequiresAggregation)
        {
            var aggregation = query.Aggregation!.Value;

            if (aggregation.GroupByFields?.IsDefaultOrEmpty == false)
            {
                var availableFields = GetAvailableFields();

                var invalidGroupFields = aggregation.GroupByFields.Value
                    .Where(field => !availableFields.ContainsKey(field))
                    .ToList();

                if (invalidGroupFields.Count > 0)
                {
                    return QueryValidationResult.Failure(
                        $"Unknown group by fields: {FormatFieldNamesForError(invalidGroupFields)}");
                }
            }

            if (aggregation.Statistics?.IsDefaultOrEmpty == false)
            {
                var availableFields = GetAvailableFields();

                var invalidStatField = aggregation.Statistics.Value
                    .Where(stat => !string.IsNullOrEmpty(stat.OnStatisticField) && !availableFields.ContainsKey(stat.OnStatisticField))
                    .Select(stat => stat.OnStatisticField)
                    .FirstOrDefault();

                if (invalidStatField is not null)
                {
                    return QueryValidationResult.Failure(
                        $"Unknown statistics field: {FormatFieldNameForError(invalidStatField)}");
                }
            }
        }

        return QueryValidationResult.Success(warnings.Count > 0 ? warnings : null);
    }

    public UnifiedQuery OptimizeQuery(UnifiedQuery query, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        // Apply default ordering if none specified, skipping aggregated/distinct queries
        // and falling back to objectid when the declared primary ID is hidden.
        var orderBy = query.OrderBy;
        if (orderBy?.IsDefaultOrEmpty != false &&
            !query.RequiresAggregation &&
            query.Aggregation?.Distinct != true)
        {
            var primaryIdField = resource.FindPrimaryIdField();
            var defaultOrderField = primaryIdField is { Hidden: false } ? primaryIdField : null;
            orderBy = ImmutableArray.Create(new OrderByClause(
                defaultOrderField?.Name ?? FieldNames.ObjectId,
                ascending: true,
                defaultOrderField?.Type ?? MetadataV2FieldType.BigInteger));
        }

        // Optimize field selection
        var outFields = query.OutFields;
        if (outFields?.IsDefaultOrEmpty == false)
        {
            // Remove duplicate fields (case-insensitive)
            var uniqueFields = outFields.Value
                .GroupBy(field => field, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToImmutableArray();

            if (uniqueFields.Length != outFields.Value.Length)
            {
                outFields = uniqueFields;
            }
        }

        // Optimize limits
        var limit = query.Limit;
        if (limit.HasValue && limit.Value > MaxReasonableLimit)
        {
            QueryLog.LargeLimitOptimized(_logger, limit.Value, MaxReasonableLimit);
            limit = MaxReasonableLimit;
        }

        // Apply optimizations if any changes were made
        if (!Nullable.Equals(orderBy, query.OrderBy) ||
            !Nullable.Equals(outFields, query.OutFields) ||
            limit != query.Limit)
        {
            return query with
            {
                OrderBy = orderBy,
                OutFields = outFields,
                Limit = limit
            };
        }

        return query;
    }

    public FeatureQuery ToFeatureQuery(UnifiedQuery query, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        // Convert filter
        SqlFragment? sqlFilter = null;
        var filter = query.Filter;
        if (filter?.GetFilterExpression() is { } filterExpression)
        {
            // Note: `filter` is `QueryFilter?` (a nullable *struct*), so the pattern
            // match above only proves the extracted `filterExpression` result is
            // non-null — it does not narrow `filter` itself. Keep using `filter?.`
            // below rather than a bare `filter.` member access.
            try
            {
                sqlFilter = _filterTranslator.Translate(filterExpression, resource);
            }
            catch (Exception ex)
            {
                // Falling back is only safe when the caller supplied an explicit SQL
                // fragment alongside the expression. Expression-only filters (the normal
                // CQL2/OGC/where-clause path) have no fragment; swallowing the failure
                // there would silently execute the query with NO filter at all,
                // over-exposing data instead of surfacing an error.
                if (filter.GetValueOrDefault().GetSqlFragment() is not { } fallbackFragment)
                {
                    throw;
                }

                QueryLog.FilterTranslationFailed(_logger, ex);
                sqlFilter = fallbackFragment;
            }
        }
        else if (filter?.GetSqlFragment() is { } sqlFragment)
        {
            sqlFilter = sqlFragment;
        }

        // Convert output CRS
        var outputSrid = query.OutputCrs?.Srid;
        var outputAxisOrder = query.OutputCrs?.AxisOrder;

        // Convert to FeatureQuery
        var featureQuery = new FeatureQuery
        {
            SqlFilter = sqlFilter,
            ObjectIds = query.ObjectIds,
            OutFields = CanonicalizeOutFields(query.OutFields, resource),
            JsonFields = FeatureQuery.JsonFieldsOf(resource.SchemaFields),
            Offset = query.Offset,
            Limit = query.Limit,
            OrderBy = query.OrderBy,
            SpatialReferenceSrid = resource.ReadSrid(),
            GeometryType = resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None,
            PublicIdAttributeName = ResolvePublicIdAttributeName(resource),
            OutputSrid = outputSrid,
            OutputAxisOrder = outputAxisOrder,
            SpatialFilter = query.SpatialFilter,
            TemporalFilter = query.TemporalFilter,
            Distinct = query.Aggregation?.Distinct ?? false,
            SqlFilterSupplementsWhere = query.Extensions != null &&
                query.Extensions.TryGetValue(FeatureQuery.SqlFilterSupplementsWhereExtensionKey, out var supplementsWhere) &&
                supplementsWhere is true
        };

        if (query.Extensions?.TryGetValue("includeNullGeometry", out var includeNullGeometryValue) == true &&
            includeNullGeometryValue is bool includeNullGeometry)
        {
            featureQuery = featureQuery with { IncludeNullGeometry = includeNullGeometry };
        }

        // Handle aggregation
        if (query.RequiresAggregation)
        {
            var aggregation = query.Aggregation!.Value;
            featureQuery = featureQuery with
            {
                OutStatistics = aggregation.Statistics,
                GroupByFields = aggregation.GroupByFields
            };
        }

        return featureQuery;
    }

    public string BuildCacheKey(UnifiedQuery query, MetadataV2Object resource, string protocol)
    {
        ArgumentNullException.ThrowIfNull(resource);

        // Create a deterministic hash of the query for caching
        var keyBuilder = new StringBuilder();
        AppendKeyPart(keyBuilder, nameof(protocol), protocol);
        AppendKeyPart(keyBuilder, "ResourceId", resource.Metadata.Id);
        keyBuilder.Append("Filter=");
        AppendUnifiedFilter(keyBuilder, query.Filter);
        keyBuilder.Append(';');
        AppendSpatialFilter(keyBuilder, query.SpatialFilter);
        AppendTemporalFilter(keyBuilder, query.TemporalFilter);
        AppendImmutableArray(keyBuilder, nameof(query.ObjectIds), query.ObjectIds);
        AppendImmutableArray(keyBuilder, nameof(query.OutFields), query.OutFields);
        AppendOrderBy(keyBuilder, query.OrderBy);
        AppendQueryCrs(keyBuilder, query.OutputCrs);
        AppendAggregation(keyBuilder, query.Aggregation);
        AppendHints(keyBuilder, query.Hints);
        AppendDictionary(keyBuilder, nameof(query.Extensions), query.Extensions);
        AppendKeyPart(keyBuilder, nameof(query.Offset), query.Offset);
        AppendKeyPart(keyBuilder, nameof(query.Limit), query.Limit);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(keyBuilder.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public bool ShouldUseStreaming(UnifiedQuery query, MetadataV2Object resource, string outputFormat)
    {
        ArgumentNullException.ThrowIfNull(resource);

        // Check if streaming is hinted
        if (query.Hints?.PreferStreaming == true)
        {
            return true;
        }

        // Don't stream for aggregated queries
        if (query.RequiresAggregation)
        {
            return false;
        }

        // Don't stream if exact count is required and would be expensive
        if (query.Hints?.RequireExactCount == true && query.HasFilters)
        {
            return false;
        }

        // Don't stream for small result sets
        var effectiveLimit = query.GetEffectiveLimit(1000);
        if (effectiveLimit <= StreamingThreshold)
        {
            return false;
        }

        // Check if format supports streaming
        if (!StreamableFormats.Contains(outputFormat))
        {
            return false;
        }

        return true;
    }

    private static readonly HashSet<string> StreamableFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/geo+json",
        "application/json",
        "application/gml+xml"
    };

    public async Task<long> EstimateResultCountAsync(
        UnifiedQuery query,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (_v2GraphProvider is null)
        {
            throw new InvalidOperationException(
                $"{nameof(QueryProcessor)} was constructed without an {nameof(IMetadataV2GraphProvider)}; " +
                $"the V2 {nameof(EstimateResultCountAsync)} overload requires it to resolve the storage layer id.");
        }

        var snapshot = await _v2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(resource);
        if (!storageLayerId.HasValue)
        {
            throw new InvalidOperationException(
                $"Unable to resolve a storage layer id for Metadata v2 resource '{resource.Metadata.Id}'.");
        }

        try
        {
            var featureQuery = ToFeatureQuery(query, resource);
            return await _featureReader.CountAsync(storageLayerId.Value, featureQuery, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Logged top-level safety net: this method only feeds a streaming-vs-buffered
            // heuristic, never the actual result set, so a failed COUNT degrades to a
            // conservative estimate instead of failing the whole query.
            QueryLog.EstimateResultCountFailed(_logger, storageLayerId.Value, ex);

            // Return a conservative estimate based on query characteristics
            if (query.ObjectIds?.IsDefaultOrEmpty == false)
            {
                return query.ObjectIds.Value.Length;
            }

            if (query.Limit.HasValue)
            {
                return Math.Min(query.Limit.Value, 1000);
            }

            return 1000; // Default estimate
        }
    }

    private static ImmutableArray<string>? CanonicalizeOutFields(
        ImmutableArray<string>? outFields,
        MetadataV2Object resource)
    {
        if (!outFields.HasValue || outFields.Value.IsDefaultOrEmpty)
        {
            return outFields;
        }

        var fields = outFields.Value;

        Dictionary<string, MetadataV2Field>? index = null;
        string[]? rewritten = null;
        for (var i = 0; i < fields.Length; i++)
        {
            var requested = fields[i];
            if (requested == "*")
            {
                continue;
            }

            index ??= BuildV2FieldIndex(resource);
            if (!index.TryGetValue(requested, out var field)
                || string.Equals(requested, field.Name, StringComparison.Ordinal))
            {
                continue;
            }

            rewritten ??= fields.ToArray();
            rewritten[i] = field.Name;
        }

        return rewritten is null ? outFields : rewritten.ToImmutableArray();
    }

    private static Dictionary<string, MetadataV2Field> BuildV2FieldIndex(MetadataV2Object resource)
    {
        var index = new Dictionary<string, MetadataV2Field>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.SchemaFields)
        {
            // Skip geometry-typed and hidden (including masked) fields so validation
            // treats masked fields identically to unknown ones.
            if (field.Hidden || field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
            {
                continue;
            }
            index[field.Name] = field;
        }
        return index;
    }

    private static string? ResolvePublicIdAttributeName(MetadataV2Object resource)
    {
        var objectIdFieldName = resource.FindPrimaryIdField()?.Name ?? FieldNames.ObjectId;
        return resource.SchemaFields.Any(field => field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase))
            ? objectIdFieldName
            : null;
    }

}
