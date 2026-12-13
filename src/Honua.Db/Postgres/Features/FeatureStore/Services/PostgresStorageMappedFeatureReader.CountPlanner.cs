// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Transactions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private enum CountScope
    {
        Standalone,
        AssociatedFeatureRead
    }

    private readonly record struct CountExecutionOptions(
        CountScope Scope,
        CancellationToken CancellationToken);

    private bool ShouldUseSerialSourceSpatialCount(FeatureQuery query, bool isAssociatedFeatureRead) =>
        _preferSerialSourceSpatialCounts is { } preferSerial
            ? preferSerial && CanUseScopedSourceSpatialCount(query)
            // An omitted option only scopes counts required by an eligible bounded
            // first page of up to 100 features. Standalone counts keep PostgreSQL
            // planning, even with a limit. A count's cost does not shrink with the
            // page, so the wider bounded-read limits do not extend to counts.
            : isAssociatedFeatureRead && CanUseBoundedSpatialPlan(query) &&
              query.Limit <= MaxAutomaticSerialCountLimit && query.Offset.GetValueOrDefault() == 0;

    private const int MaxAutomaticSerialCountLimit = 100;

    private const string DisableCountJitSettings = "SELECT pg_catalog.set_config('jit', 'off', true)";

    // Each policy needs its own prepared plan on a shared pooled backend.
    private static readonly ScopedPlannerStatement CountPlanWithoutJit = new(DisableCountJitSettings, "SELECT ALL");
    private static readonly ScopedPlannerStatement SerialCountPlan = new(
        SerialSpatialPlanSettings, "SELECT ALL /* honua:serial-source-count */");
    private static readonly ScopedPlannerStatement SerialCountPlanWithoutJit = new(
        DisableCountJitSettings + ", pg_catalog.set_config('max_parallel_workers_per_gather', '0', true)",
        "SELECT ALL /* honua:serial-jit-off-source-count */");

    private bool CanUseScopedSourceSpatialCount(FeatureQuery query) =>
        _mapping.IsSourceBacked &&
        _geometryColumn != null &&
        _resource.ReadGeometryType() == MetadataV2GeometryType.Point &&
        !query.Distinct &&
        query.VersionContext is not { IsDefault: false } &&
        query.SpatialFilter is
        {
            IsSimpleEnvelope: true,
            EnvelopeMinX: not null,
            EnvelopeMinY: not null,
            EnvelopeMaxX: not null,
            EnvelopeMaxY: not null,
            SpatialRelationship: SpatialRelationship.Intersects or SpatialRelationship.EnvelopeIntersects
        } &&
        Transaction.Current == null;

    private async Task<long> ExecuteCountOnConnectionAsync(
        NpgsqlConnectionLease connection,
        FeatureQuery query,
        CountExecutionOptions options)
    {
        var sql = new SqlBuilder
        {
            CanPrecomputeCountEnvelope = options.Scope == CountScope.Standalone &&
                _preferSerialSourceSpatialCounts is null && !_disableJitForSourceSpatialCounts &&
                connection.Transaction is null && Transaction.Current is null &&
                !query.Distinct && query.VersionContext is not { IsDefault: false }
        };
        AppendCountSql(sql, query);
        // A caller-owned transaction would retain SET LOCAL beyond this count.
        var useSerialPlan = ShouldUseSerialSourceSpatialCount(query, options.Scope == CountScope.AssociatedFeatureRead);
        var disableJit = ShouldDisableJitForSpatialCount(query);
        if (connection.Transaction is null && (useSerialPlan || disableJit))
        {
            var plan = (useSerialPlan, disableJit) switch
            {
                (true, true) => SerialCountPlanWithoutJit,
                (true, false) => SerialCountPlan,
                _ => CountPlanWithoutJit
            };
            await using var batch = CreateScopedPlannerReadBatch(connection, sql, plan);
            return await ReadBatchCountAsync(batch, options.CancellationToken).ConfigureAwait(false);
        }

        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_count");
        var result = await ExecuteScalarWithPlanHealAsync(readRequest, options.CancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    // The count is the batch's second statement, so its error can surface while advancing to its result.
    private async Task<long> ReadBatchCountAsync(NpgsqlBatch batch, CancellationToken cancellationToken)
    {
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false) ||
                !await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The scoped planner batch did not return a count.");
            }

            return reader.GetInt64(0);
        }
        catch (PostgresException exception) when (IsPossibleSchemaDrift(exception))
        {
            await ThrowIfSchemaDriftAsync(exception, new SchemaDriftProbe(batch.Connection!, batch.Transaction), cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }
}
