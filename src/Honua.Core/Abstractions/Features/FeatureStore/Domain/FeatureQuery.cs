// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Features.FeatureStore.Domain;

public readonly record struct FeatureQuery
{
    public string? Where { get; init; }

    public SqlFragment? SqlFilter { get; init; }

    public const string SqlFilterSupplementsWhereExtensionKey = "sqlFilterSupplementsWhere";

    // A provider that cannot translate the extra parameterized predicates must fail closed instead of dropping them.
    public bool SqlFilterSupplementsWhere { get; init; }

    public FeatureTextSearch? TextSearch { get; init; }

    public SqlFragment? EnforcedSqlFilter { get; init; }

    // Listed fields are dropped for every protocol so a restricted role never receives a masked value.
    public ImmutableArray<string>? EnforcedMaskedFields { get; init; }

    // Captures the full-row ReadStateToken before enforced field masks strip attributes so write preconditions stay consistent.
    public bool IncludeReadStateToken { get; init; }

    public ImmutableArray<long>? ObjectIds { get; init; }

    // Continue a page read after the row with this Feature.Id. It bounds the storage key itself, so it holds when a
    // published field shares the key's alias. Leave OrderBy empty: such a read is ordered by the storage key.
    public long? AfterFeatureId { get; init; }

    public ImmutableArray<string>? OutFields { get; init; }

    // Project physical columns as one PostgreSQL record when building raw point properties.
    public bool PreferRecordPointAttributes { get; init; }

    internal bool PreferUtf8PointAttributes { get; init; }

    public bool ExcludeAttributes { get; init; }

    // Omit geometry from returned feature rows. Spatial filters and ordering still use the source geometry.
    public bool ExcludeGeometry { get; init; }

    // A JSON field's top-level number reads back as its stored JSON value, not a rounded long or double.
    public ImmutableArray<string>? JsonFields { get; init; }

    // An exact decimal reads back as a number instead of its text, so a map style compares it as clients do.
    public bool ReadDecimalsAsNumbers { get; init; }

    public SpatialFilter? SpatialFilter { get; init; }

    public MetadataV2GeometryType? GeometryType { get; init; }

    public string? PublicIdAttributeName { get; init; }

    // ID-only reads return storage keys unless a protocol explicitly requests numeric public IDs.
    public bool ReturnPublicObjectIds { get; init; }

    public int? SpatialReferenceSrid { get; init; }

    public int? OutputSrid { get; init; }

    public DatumTransformationSelection? OutputDatumTransformation { get; init; }

    public DatumTransformationSelection? SpatialFilterDatumTransformation { get; init; }

    public AxisOrder? OutputAxisOrder { get; init; }

    public RasterPointGrid? RasterPointGrid { get; init; }

    public TemporalFilter? TemporalFilter { get; init; }

    public bool IncludeNullGeometry { get; init; }

    // This flag only decides whether storage keeps Z in the canonical WKB; output adapters still choose whether to emit it.
    public bool IncludeZ { get; init; }

    public bool IncludeM { get; init; }

    public int? Offset { get; init; }

    public int? ResultOffset
    {
        readonly get => Offset;
        init => Offset = value;
    }

    public int? Limit { get; init; }

    public int? ResultRecordCount
    {
        readonly get => Limit;
        init => Limit = value;
    }

    public ImmutableArray<OrderByClause>? OrderBy { get; init; }

    public bool Distinct { get; init; }

    public ImmutableArray<StatisticDefinition>? OutStatistics { get; init; }

    public ImmutableArray<string>? GroupByFields { get; init; }

    public ImmutableDictionary<string, MetadataV2FieldType>? GroupByFieldTypes { get; init; }

    public ImmutableArray<HavingCondition>? Having { get; init; }

    public TopFilter? TopFilter { get; init; }

    // A null version must run the non-versioned base query.
    public VersionContext? VersionContext { get; init; }

    // Bound named parameter values for a parameterized sql-query storage binding.
    public SqlQueryParameterValues? SqlQueryParameters { get; init; }

    // A background job's streaming read runs under the job's budget instead of the serving statement timeout.
    public TimeSpan? StatementBudget { get; init; }

    public static ImmutableArray<string>? JsonFieldsOf(IReadOnlyList<MetadataV2Field> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var jsonFields = fields.Where(static field => field.Type == MetadataV2FieldType.Json)
            .Select(static field => field.Name)
            .ToImmutableArray();
        return jsonFields.IsEmpty ? null : jsonFields;
    }

    public static FeatureQuery WithWhere(string where)
        => new() { Where = where };

    public static FeatureQuery WithSqlFilter(SqlFragment sqlFilter)
        => new() { SqlFilter = sqlFilter };

    public static FeatureQuery WithSpatialFilter(SpatialFilter spatialFilter)
        => new() { SpatialFilter = spatialFilter };

    // NearestCount selects the N nearest features in all; Offset and Limit page within them, and Limit
    // (which carries the service record cap) bounds every page.
    public int? ResolveNearestNeighborRowLimit()
    {
        var remaining = NearestNeighborRowsAfterOffset();
        return remaining.HasValue && Limit.HasValue
            ? Math.Min(remaining.Value, Limit.Value)
            : remaining ?? Limit;
    }

    public bool NearestNeighborCountExceedsLimit()
        => NearestNeighborRowsAfterOffset() is int remaining && Limit is int limit && remaining > limit;

    private int? NearestNeighborRowsAfterOffset()
        => SpatialFilter is { SpatialRelationship: SpatialRelationship.NearestNeighbor, NearestCount: int nearestCount }
            ? Math.Max(0, nearestCount - Offset.GetValueOrDefault())
            : null;
}

public readonly record struct TemporalFilter
{
    public required string PropertyName { get; init; }

    public required TemporalPropertyType PropertyType { get; init; }

    public string? EndPropertyName { get; init; }

    public DateTimeOffset? Start { get; init; }

    public DateTimeOffset? End { get; init; }

    // Off for every protocol whose time parameter selects dated features only.
    public bool IncludeUndated { get; init; }
}

public enum TemporalPropertyType
{
    DateTime,

    Date
}

public readonly record struct SpatialFilter
{
    public required byte[] Geometry { get; init; }

    public int? Srid { get; init; }

    public required SpatialRelationship SpatialRelationship { get; init; }

    public string? RelationPattern { get; init; }

    public double? Distance { get; init; }

    public DistanceUnit DistanceUnit { get; init; }

    public bool IsSimpleEnvelope { get; init; }

    public bool AllowEnvelopeOnly { get; init; }

    public double? EnvelopeMinX { get; init; }

    public double? EnvelopeMinY { get; init; }

    public double? EnvelopeMaxX { get; init; }

    public double? EnvelopeMaxY { get; init; }

    public int? NearestCount { get; init; }

    public bool ReturnDistance { get; init; }

    // Each antimeridian half is tested on its own because the union box would cover every longitude.
    public bool AntimeridianSplit { get; init; }

    internal (double MinX, double MinY, double MaxX, double MaxY)? GetBboxCoveringBounds(int? layerSrid)
    {
        if (SpatialRelationship is SpatialRelationship.Disjoint
                or SpatialRelationship.WithinDistance
                or SpatialRelationship.BeyondDistance
                or SpatialRelationship.NearestNeighbor
                or SpatialRelationship.Relation
            || Distance is > 0
            || (Srid is > 0 && Srid != layerSrid)
            || EnvelopeMinX is not { } minX
            || EnvelopeMinY is not { } minY
            || EnvelopeMaxX is not { } maxX
            || EnvelopeMaxY is not { } maxY)
        {
            return null;
        }

        return (minX, minY, maxX, maxY);
    }

    public static SpatialFilter Create(
        byte[] geometry,
        SpatialRelationship spatialRelationship,
        int? srid = null,
        bool isSimpleEnvelope = false,
        bool allowEnvelopeOnly = false,
        double? envelopeMinX = null,
        double? envelopeMinY = null,
        double? envelopeMaxX = null,
        double? envelopeMaxY = null)
        => new()
        {
            Geometry = geometry,
            SpatialRelationship = spatialRelationship,
            Srid = srid,
            IsSimpleEnvelope = isSimpleEnvelope,
            AllowEnvelopeOnly = allowEnvelopeOnly,
            EnvelopeMinX = envelopeMinX,
            EnvelopeMinY = envelopeMinY,
            EnvelopeMaxX = envelopeMaxX,
            EnvelopeMaxY = envelopeMaxY
        };

    public static SpatialFilter CreateDistanceFilter(
        byte[] geometry,
        double distance,
        DistanceUnit unit = DistanceUnit.Meters,
        bool withinDistance = true,
        int? srid = null)
        => new()
        {
            Geometry = geometry,
            Srid = srid,
            SpatialRelationship = withinDistance ? SpatialRelationship.WithinDistance : SpatialRelationship.BeyondDistance,
            Distance = distance,
            DistanceUnit = unit
        };

    public static SpatialFilter CreateKnnFilter(byte[] geometry, int count, bool returnDistance = false, int? srid = null)
        => new()
        {
            Geometry = geometry,
            Srid = srid,
            SpatialRelationship = SpatialRelationship.NearestNeighbor,
            NearestCount = count,
            ReturnDistance = returnDistance
        };
}

public enum NullOrdering
{
    Default = 0,

    NullsFirst,

    NullsLast
}

public readonly record struct OrderByClause
{
    public required string Field { get; init; }

    public bool Ascending { get; init; } = true;

    public MetadataV2FieldType? FieldType { get; init; }

    public NullOrdering NullOrdering { get; init; }

    // Orders text by code point instead of by the store's locale, so that pages of several sources can be merged.
    public bool ByCodePoint { get; init; }

    [SetsRequiredMembers]
    public OrderByClause(string field, bool ascending = true, MetadataV2FieldType? fieldType = null)
    {
        Field = field;
        Ascending = ascending;
        FieldType = fieldType;
    }

    public static OrderByClause Asc(string field)
        => new() { Field = field, Ascending = true };

    public static OrderByClause Desc(string field)
        => new() { Field = field, Ascending = false };
}

public enum SpatialRelationship
{
    Intersects,

    // Within is the filter inside the feature, and the operands stay in that order.
    Within,

    // Contains is the filter around the feature, and the operands stay in that order.
    Contains,

    EnvelopeIntersects,

    Crosses,

    Touches,

    Overlaps,

    Disjoint,

    Equals,

    WithinDistance,

    BeyondDistance,

    NearestNeighbor,

    Relation
}

public enum DistanceUnit
{
    Meters,

    Feet,

    Kilometers,

    Miles
}
