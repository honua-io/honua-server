// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private enum FeatureSelectProjection
    {
        Default,
        Json,
        RasterGeometry,
        RasterPoints,
        ManagedSnapshot,
        PageWithTotal
    }

    private readonly record struct ManagedSnapshotOrdinals
    {
        public required int Geometry { get; init; }

        public required int Attributes { get; init; }
    }

    private readonly record struct ManagedSnapshotReadContext(
        ManagedSnapshotOrdinals Ordinals,
        FeatureAttributeReadContext AttributesReader,
        string[]? NumericDecimalFields = null);

    private string BuildReadStateProjection(FeatureSelectProjection projection)
        => projection == FeatureSelectProjection.ManagedSnapshot
            ? $", ST_AsBinary(\"geometry\"::geometry) AS __honua_snapshot_geometry, {ValidateAndQuoteIdentifier(_mapping.AttributesColumn!)} AS __honua_snapshot_attributes"
            : string.Empty;

    private async Task<Feature?> ReadManagedSnapshotAsync(FeatureQuery query, CancellationToken cancellationToken)
    {
        // Managed partition + objectid is unique. Avoid the page's display-column
        // pruning so the internal snapshot still includes hidden raw columns.
        var sql = BuildFeatureSelectCore(query with { Limit = null },
            (FeatureSelectProjection.ManagedSnapshot, ProbeLimit: false), comparison: null);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateReadCommand(connection, sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var row = ReadManagedSnapshotFeature(
            reader,
            new ManagedSnapshotReadContext(
                ResolveSnapshotOrdinals(reader),
                FeatureAttributeReadContext.ExactNumbers,
                query.ReadDecimalsAsNumbers ? _decimalFields : null));
        ReportOmittedGeometries(row.GeometryOmitted ? 1 : 0, query);
        return row.Feature;
    }

    private static bool ShouldProbeSnapshotPage(FeatureQuery query) =>
        IsNearestNeighborQuery(query)
            ? query.NearestNeighborCountExceedsLimit()
            : query.Limit is > 0 and < int.MaxValue;

    private async Task<QueryResult<Feature>> QueryManagedSnapshotsAsync(
        FeatureQuery query,
        CancellationToken cancellationToken)
    {
        var probe = ShouldProbeSnapshotPage(query);
        var sql = BuildFeatureSelectCore(query, (FeatureSelectProjection.ManagedSnapshot, probe), comparison: null);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (items, omittedGeometryCount) = await ReadManagedSnapshotRowsAsync(
            connection,
            new ManagedSnapshotReadPlan { Query = query, Sql = sql, Probe = probe },
            cancellationToken).ConfigureAwait(false);
        ReportOmittedGeometries(omittedGeometryCount, query);

        var hasMore = probe && items.Count > query.Limit!.Value;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        return await BuildManagedSnapshotResultAsync(
            connection,
            new ManagedSnapshotPage { Query = query, Items = items.ToImmutable(), HasMore = hasMore },
            cancellationToken)
            .ConfigureAwait(false);
    }

    private readonly record struct ManagedSnapshotReadPlan
    {
        public required FeatureQuery Query { get; init; }
        public required SqlBuilder Sql { get; init; }
        public required bool Probe { get; init; }
    }

    private async Task<(ImmutableArray<Feature>.Builder Items, long OmittedGeometryCount)> ReadManagedSnapshotRowsAsync(
        NpgsqlConnectionLease connection,
        ManagedSnapshotReadPlan plan,
        CancellationToken cancellationToken)
    {
        var items = ImmutableArray.CreateBuilder<Feature>();
        var omittedGeometryCount = 0L;
        await using var command = CreateReadCommand(connection, plan.Sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var snapshotContext = new ManagedSnapshotReadContext(
            ResolveSnapshotOrdinals(reader),
            new FeatureAttributeReadContext(_jsonFields),
            plan.Query.ReadDecimalsAsNumbers ? _decimalFields : null);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = ReadManagedSnapshotFeature(reader, snapshotContext);
            if (row.GeometryOmitted && (!plan.Probe || items.Count < plan.Query.Limit!.Value))
            {
                omittedGeometryCount++;
            }

            items.Add(row.Feature);
        }

        return (items, omittedGeometryCount);
    }

    private readonly record struct ManagedSnapshotPage
    {
        public required FeatureQuery Query { get; init; }

        public required ImmutableArray<Feature> Items { get; init; }

        public required bool HasMore { get; init; }
    }

    private async Task<QueryResult<Feature>> BuildManagedSnapshotResultAsync(
        NpgsqlConnectionLease connection,
        ManagedSnapshotPage page,
        CancellationToken cancellationToken)
    {
        // Match QueryNearestNeighborsAsync: its total describes the bounded page,
        // and a probe inside the nearest set is the only evidence of another row.
        if (IsNearestNeighborQuery(page.Query))
        {
            return QueryResult<Feature>.Create(page.Items.Length, page.Items, page.HasMore);
        }

        var offset = page.Query.Offset.GetValueOrDefault();
        var end = (long)offset + page.Items.Length;
        // An empty later page or LIMIT 0 cannot establish the number of authorized rows.
        if (!page.HasMore && (page.Items.Length > 0 || (offset == 0 && page.Query.Limit != 0)))
        {
            return QueryResult<Feature>.Create(end, page.Items, hasMoreResults: false);
        }

        var countOptions = new CountExecutionOptions(CountScope.AssociatedFeatureRead, cancellationToken);
        var totalCount = Math.Max(
            await ExecuteCountOnConnectionAsync(connection, page.Query, countOptions).ConfigureAwait(false),
            page.HasMore ? end + 1 : 0);
        var hasMore = page.HasMore || (page.Query.Limit == 0 && offset < totalCount);
        return QueryResult<Feature>.Create(totalCount, page.Items, hasMore);
    }

    private static ManagedSnapshotOrdinals ResolveSnapshotOrdinals(NpgsqlDataReader reader) => new()
    {
        Geometry = reader.GetOrdinal("__honua_snapshot_geometry"),
        Attributes = reader.GetOrdinal("__honua_snapshot_attributes")
    };

    private FeatureRowRead ReadManagedSnapshotFeature(NpgsqlDataReader reader, ManagedSnapshotReadContext context)
    {
        // The displayed schema projection can add nulls or hide stored fields. Only
        // the original row from this same authorized snapshot can match the writer.
        var visibleRow = ReadFeatureRow(
            reader,
            new MappedFeatureRowContext
            {
                AttributesReader = context.AttributesReader,
                NumericDecimalFields = context.NumericDecimalFields
            });
        var visible = visibleRow.Feature;
        var attributes = _dictionaryPool.Get();
        try
        {
            if (!reader.IsDBNull(context.Ordinals.Attributes))
            {
                FeatureAttributeJsonReader.ReadInto(reader.GetString(context.Ordinals.Attributes), attributes);
            }

            attributes[FieldNames.ObjectId] = visible.Id;
            var rawGeometry = reader.IsDBNull(context.Ordinals.Geometry) ? null : reader.GetFieldValue<byte[]>(context.Ordinals.Geometry);
            var raw = Feature.Create(visible.Id, rawGeometry, attributes.ToImmutableDictionary());
            var snapshot = visible with
            {
                ReadStateToken = FeatureStateToken.Compute(raw),
                EditValidationAttributes = raw.Attributes
            };
            return new FeatureRowRead { Feature = snapshot, GeometryOmitted = visibleRow.GeometryOmitted };
        }
        finally
        {
            attributes.Clear();
            _dictionaryPool.Return(attributes);
        }
    }
}
