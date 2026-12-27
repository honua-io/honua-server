// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Transactions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private bool ShouldDisableJitForSpatialCount(FeatureQuery query) =>
        _disableJitForSourceSpatialCounts && CanUseScopedPointViewportPlan(query);

    private bool ShouldUseSerialSpatialPlan(FeatureQuery query) =>
        _preferSerialBoundedSpatialReads is not false && CanUseBoundedSpatialPlan(query);

    // A parallel worker launch costs more than a bounded bbox page. On 100K points a
    // 101-row page at offset 100 took 11 ms parallel and 0.9 ms serial, and serial was
    // still faster at offset 5,000 and for 1,001-row pages (13.2 ms vs 2.8 ms). Pages
    // of up to 1,000 rows and next-link pages through offset 1,000 stay eligible.
    internal const int MaxBoundedSpatialPlanLimit = 1000;
    internal const int MaxBoundedSpatialPlanOffset = 1000;

    private bool CanUseBoundedSpatialPlan(FeatureQuery query) =>
        CanUseScopedPointViewportPlan(query) &&
        query.Limit is > 0 and <= MaxBoundedSpatialPlanLimit &&
        query.Offset.GetValueOrDefault() is >= 0 and <= MaxBoundedSpatialPlanOffset &&
        HasDefaultPlannerOrder(query) &&
        !query.IncludeNullGeometry;

    private bool CanUseScopedPointViewportPlan(FeatureQuery query) =>
        _resource.ReadGeometryType() == MetadataV2GeometryType.Point && CanUseScopedViewportPlan(query);

    private bool IsLineOrPolygonSource() =>
        _resource.ReadGeometryType() is MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString
            or MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon;

    // Generic plans can underestimate broad viewports and sort every matching
    // geometry on disk. Plan against the bounds, allowing parallel workers
    // unless other requests are already queued for the full pool.
    private bool ShouldReplanOrderedViewport(FeatureQuery query, int maxLimit = MaxBoundedSpatialPlanLimit) =>
        IsLineOrPolygonSource() && CanUseScopedViewportPlan(query) && _layerDiscriminatorColumn is null &&
        query.Limit is > 0 && query.Limit <= maxLimit && query.Offset.GetValueOrDefault() == 0 &&
        query.StatementBudget is null && !query.IncludeNullGeometry && !query.IncludeReadStateToken &&
        query.SpatialFilter is { ReturnDistance: false } && HasOnlySpatialPredicate(query) &&
        HasDefaultPlannerOrder(query);

    private bool CanUseScopedSpatialPlan(FeatureQuery query) =>
        _mapping.IsSourceBacked &&
        !_mapping.IsSqlQuery &&
        _geometryColumn != null &&
        !query.Distinct &&
        query.VersionContext is not { IsDefault: false } &&
        // SET LOCAL would outlive the batch in an outer transaction. Exclude
        // ambient scopes here and borrowed explicit transactions after opening
        // the connection lease at each read site.
        Transaction.Current == null;

    private bool CanUseScopedViewportPlan(FeatureQuery query) =>
        CanUseScopedSpatialPlan(query) && HasSimpleViewport(query);

    private static bool HasSimpleViewport(FeatureQuery query) =>
        query.SpatialFilter is
        {
            IsSimpleEnvelope: true,
            EnvelopeMinX: not null,
            EnvelopeMinY: not null,
            EnvelopeMaxX: not null,
            EnvelopeMaxY: not null,
            SpatialRelationship: SpatialRelationship.Intersects or SpatialRelationship.EnvelopeIntersects
        };

    private bool HasDefaultPlannerOrder(FeatureQuery query)
    {
        if (query.OrderBy is not { } orderBy || orderBy.IsDefaultOrEmpty)
        {
            return true;
        }

        // Protocol query normalization makes the default primary-ID ordering
        // explicit. Keep that equivalent shape eligible without changing its SQL.
        return orderBy.Length == 1 &&
               orderBy[0] is { Ascending: true, NullOrdering: NullOrdering.Default } ordering &&
               string.Equals(ordering.Field, _primaryIdFieldName,
                   StringComparison.OrdinalIgnoreCase);
    }

    private const string DisableJitSettings = "SELECT pg_catalog.set_config('jit', 'off', true)";

    private const string SerialSpatialPlanSettings =
        "SELECT pg_catalog.set_config('max_parallel_workers_per_gather', '0', true)";

    private sealed record ScopedPlannerStatement(string Settings, string SelectPrefix);

    private static readonly ScopedPlannerStatement SerialSpatialPlan = new(SerialSpatialPlanSettings, "SELECT ALL");

    private static readonly ScopedPlannerStatement CustomOrderedViewportPlan = new(
        "SELECT CASE WHEN pg_catalog.current_setting('plan_cache_mode') = 'auto' " +
        "THEN pg_catalog.set_config('plan_cache_mode', 'force_custom_plan', true) END",
        "SELECT ALL /* honua:custom-ordered-viewport */");

    private static readonly ScopedPlannerStatement SerialOrderedViewportCountPlan = new(
        CustomOrderedViewportPlan.Settings +
        ", pg_catalog.set_config('max_parallel_workers_per_gather', '0', true)" +
        ", pg_catalog.set_config('jit', 'off', true)",
        "SELECT ALL /* honua:serial-ordered-viewport-count */");

    private static readonly ScopedPlannerStatement SerialOrderedViewportPagePlan = new(
        SerialOrderedViewportCountPlan.Settings, "SELECT ALL /* honua:serial-ordered-viewport-page */");

    // Keep forced-custom samples out of the prepared cost history shared by other page sizes.
    private static readonly ScopedPlannerStatement CustomPointViewportPlan = new(
        SerialSpatialPlanSettings + ", pg_catalog.set_config('plan_cache_mode', 'force_custom_plan', true)",
        "SELECT ALL /* honua:custom-point-viewport */");

    private const string ReusablePointSettings =
        "CASE WHEN pg_catalog.current_setting('plan_cache_mode') = 'auto' " +
        "THEN pg_catalog.set_config('plan_cache_mode', 'force_generic_plan', true) END";

    private static readonly ScopedPlannerStatement ReusablePointPagePlan = new(
        SerialSpatialPlanSettings + ", " + ReusablePointSettings, "SELECT ALL /* honua:tiny-point-page */");

    private static readonly ScopedPlannerStatement ReusablePointMapPlan = new(
        "SELECT " + ReusablePointSettings, "SELECT ALL /* honua:tiny-point-map */");

    private static readonly ScopedPlannerStatement ProjectedPointPlan = new(
        DisableJitSettings, "SELECT ALL /* honua:projected-point-viewport */");

    // World tiles and street-level tiles reuse the same SQL with very different selectivity.
    private static readonly ScopedPlannerStatement ProjectedGridPointPlan = new(
        CustomOrderedViewportPlan.Settings + ", pg_catalog.set_config('jit', 'off', true)",
        "SELECT ALL /* honua:projected-grid-points */");

    // Before PostgreSQL 18, prefetching a single page ahead repeats a buffer lookup for each cached heap
    // page of a bitmap scan. From 18 on, scans use read streams and 0 would force synchronous reads.
    // A tablespace's own effective_io_concurrency takes precedence over this setting.
    private const string SkipSinglePagePrefetchSettings =
        "CASE WHEN pg_catalog.current_setting('server_version_num')::int < 180000 " +
        "AND pg_catalog.current_setting('effective_io_concurrency') = '1' " +
        "THEN pg_catalog.set_config('effective_io_concurrency', '0', true) END";

    private static readonly ScopedPlannerStatement FilteredPointMapPlan = new(
        CustomOrderedViewportPlan.Settings + ", " + SkipSinglePagePrefetchSettings,
        "SELECT ALL /* honua:filtered-point-map */");

    private ScopedPlannerStatement? ResolveFeatureReadPlan(FeatureQuery query, FeatureReadOpenOptions options, SqlBuilder sql)
    {
        // Streaming callers can request one extra row to detect the next page.
        var maxLimit = options.PlanMode == FeatureReadPlanMode.Default
            ? MaxBoundedSpatialPlanLimit + 1
            : MaxBoundedSpatialPlanLimit;
        // Some next-page probes keep an explicit match-all predicate. Normalize
        // only for plan selection. The secured query and its SQL stay intact.
        var viewport = options.PagingMode == FeatureReadPagingMode.ProbeNextPage &&
            query.Where is { } where && LegacyWhereClauseParser.IsTrueLiteral(where.Trim())
            ? query with { Where = null }
            : query;
        if (options.PagingMode is FeatureReadPagingMode.Exact or FeatureReadPagingMode.ProbeNextPage &&
            options.Projection == FeatureSelectProjection.Default && ShouldReplanOrderedViewport(viewport, maxLimit))
        {
            return _preferSerialBoundedSpatialReads is not false && IsAdmissionSaturated()
                ? SerialOrderedViewportPagePlan
                : CustomOrderedViewportPlan;
        }

        if (options.PlanMode == FeatureReadPlanMode.AllowSerial && sql.ProjectsMatchedTotal)
        {
            return FirstPageTotalPlan;
        }

        if (options.PlanMode == FeatureReadPlanMode.AllowSerial && ShouldUseSerialSpatialPlan(query))
        {
            return ResolveSerialSpatialPlan(query, options);
        }

        return ResolveRasterPlan(query, options);
    }

    private ScopedPlannerStatement? ResolveRasterPlan(FeatureQuery query, FeatureReadOpenOptions options)
    {
        var projection = options.Projection;
        if (projection == FeatureSelectProjection.RasterPoints && query.StatementBudget is null &&
            (query.OutputSrid ?? _advertisedSrid) == _storageSrid &&
            CanUseScopedPointViewportPlan(query) && CanStreamRasterPoints(query) && CanReadNativeRasterPoints(query))
        {
            // A generic bbox estimate can hide useful intersections of a GiST and an attribute index.
            if (query.SqlFilter is { Parameters.Count: > 0 })
            {
                return FilteredPointMapPlan;
            }

            return CanReuseTinyPointPlan(query, options.Window) ? ReusablePointMapPlan : null;
        }

        // PostgreSQL prices every Mercator clamp branch, even though point layers only use the cheapest one.
        if (projection is FeatureSelectProjection.RasterGeometry or FeatureSelectProjection.RasterPoints &&
            query.StatementBudget is null &&
            GeographicSridClassifier.IsGeographicSrid(_storageSrid) &&
            SpatialReferenceExtensions.IsWebMercatorSrid(query.OutputSrid ?? _advertisedSrid) &&
            CanUseScopedPointViewportPlan(query))
        {
            return projection == FeatureSelectProjection.RasterPoints &&
                   CanStreamRasterPoints(query) && CanReadMercatorGridPoints(query)
                ? ProjectedGridPointPlan
                : ProjectedPointPlan;
        }

        return null;
    }

    private ScopedPlannerStatement ResolveSerialSpatialPlan(FeatureQuery query, FeatureReadOpenOptions options)
    {
        if (options.PagingMode is FeatureReadPagingMode.ProbeNextPage or FeatureReadPagingMode.Exact &&
            options.Projection == FeatureSelectProjection.Default)
        {
            if (ShouldReplanPointPage(query) &&
                (options.PagingMode == FeatureReadPagingMode.ProbeNextPage || CanReuseTinyPointPlan(query)))
            {
                return CustomPointViewportPlan;
            }

            if (CanReuseTinyPointPlan(query))
            {
                return ReusablePointPagePlan;
            }
        }

        return SerialSpatialPlan;
    }

    // In tiny windows, planning can cost more than the indexed read. Wider windows can
    // switch to a primary-key scan, so keep them out of the reusable statement.
    // For maps, measure the actual search including the symbol margin. A wrapped
    // margin adds a second strip with a different index predicate.
    private bool CanReuseTinyPointPlan(FeatureQuery query, RasterPointWindow? window = null) =>
        _layerDiscriminatorColumn is null &&
        query.Offset.GetValueOrDefault() == 0 &&
        query.StatementBudget is null && !query.IncludeReadStateToken && HasOnlySpatialPredicate(query) &&
        query.SpatialFilter is { ReturnDistance: false } filter && window?.AcrossDateline is null &&
        CanUseExactPointEnvelope(query, window?.Search ?? filter, axisDivisor: 1024);

    private static bool HasOnlySpatialPredicate(FeatureQuery query) =>
        string.IsNullOrWhiteSpace(query.Where) && query.SqlFilter is null && query.EnforcedSqlFilter is null &&
        query.TextSearch is null && query.TemporalFilter is null && query.ObjectIds is null && query.AfterFeatureId is null && query.TopFilter is null;

    // For a first 100-point viewport page the best access path depends on the actual
    // bounds. PostgreSQL can otherwise reuse a generic prepared plan for very
    // different extents on the same connection. Replanning costs CPU, so it is opt-in.
    private bool ShouldReplanPointPage(FeatureQuery query) =>
        ForceCustomPlanForPointViewports && query.Limit == 100 && query.Offset.GetValueOrDefault() == 0 &&
        HasOnlySpatialPredicate(query);

    private NpgsqlBatch CreateRawPointSpatialReadBatch(NpgsqlConnection connection, SqlBuilder sql, FeatureQuery query) =>
        CreateScopedPlannerReadBatch(connection, sql, ShouldReplanPointPage(query) ? CustomPointViewportPlan : SerialSpatialPlan);

    private static NpgsqlBatch CreateScopedPlannerReadBatch(
        NpgsqlConnection connection, SqlBuilder sql, ScopedPlannerStatement plan)
    {
        var queryCommand = new NpgsqlBatchCommand(sql.BuildScopedSelect(plan));
        sql.BindTo(queryCommand.Parameters);

        // One Sync/implicit transaction keeps SET LOCAL scoped to this batch,
        // including cancellation, SQL errors and reader disposal. Error barriers
        // would introduce transaction boundaries between these two statements.
        var batch = new NpgsqlBatch(connection) { EnableErrorBarriers = false };
        batch.BatchCommands.Add(new NpgsqlBatchCommand(plan.Settings));
        batch.BatchCommands.Add(queryCommand);
        return batch;
    }
}
