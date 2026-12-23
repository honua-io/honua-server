// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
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
            ? preferSerial && CanUseScopedPointViewportPlan(query)
            // An omitted option only scopes counts required by an eligible bounded
            // first page of up to 100 features. Standalone counts keep PostgreSQL
            // planning, even with a limit. A count's cost does not shrink with the
            // page, so the wider bounded-read limits do not extend to counts.
            : isAssociatedFeatureRead && CanUseBoundedSpatialPlan(query) &&
              query.Limit <= MaxAutomaticSerialCountLimit && query.Offset.GetValueOrDefault() == 0;

    private const int MaxAutomaticSerialCountLimit = 100;

    // Each policy needs its own prepared plan on a shared pooled backend.
    private static readonly ScopedPlannerStatement CountPlanWithoutJit = new(DisableJitSettings, "SELECT ALL");
    private static readonly ScopedPlannerStatement SerialCountPlan = new(
        SerialSpatialPlanSettings, "SELECT ALL /* honua:serial-source-count */");
    private static readonly ScopedPlannerStatement SerialCountPlanWithoutJit = new(
        DisableJitSettings + ", pg_catalog.set_config('max_parallel_workers_per_gather', '0', true)",
        "SELECT ALL /* honua:serial-jit-off-source-count */");

    // Avoid competing for parallel workers and JIT time while requests queue for
    // the shared admission gate. Source-bound pools also acquire slots here.
    private bool IsAdmissionSaturated() =>
        AdmissionGate?.GetPressure() is { QueuedWaiters: > 0, InFlight: > 1, CurrentLimit: > 0 } pressure &&
        pressure.InFlight >= pressure.CurrentLimit;

    private ScopedPlannerStatement? ResolveCountPlan(FeatureQuery query, CountScope scope)
    {
        if (ShouldReplanOrderedViewport(query))
        {
            return _preferSerialSourceSpatialCounts is not false && IsAdmissionSaturated()
                ? SerialOrderedViewportCountPlan
                : CustomOrderedViewportPlan;
        }

        var serial = ShouldUseSerialSourceSpatialCount(query, scope == CountScope.AssociatedFeatureRead);
        return (serial, ShouldDisableJitForSpatialCount(query)) switch
        {
            (true, true) => SerialCountPlanWithoutJit,
            (true, false) => SerialCountPlan,
            (false, true) => CountPlanWithoutJit,
            _ => null
        };
    }

    private async Task<long> ExecuteCountOnConnectionAsync(
        NpgsqlConnectionLease connection,
        FeatureQuery query,
        CountExecutionOptions options)
    {
        var skipped = options.Scope == CountScope.AssociatedFeatureRead
            ? await FindSkippedRowsAsync(connection, query, options.CancellationToken).ConfigureAwait(false)
            : null;
        var sql = AppendCount(new SqlBuilder { ReusesTableTotal = CanReuseTableTotal(connection), SkippedRows = skipped }, query);

        // A caller-owned transaction would retain SET LOCAL beyond this count.
        if (connection.Transaction is null && ResolveCountPlan(query, options.Scope) is { } plan)
        {
            await using var batch = CreateScopedPlannerReadBatch(connection, sql, plan);
            return await ReadBatchCountAsync(batch, options.CancellationToken).ConfigureAwait(false);
        }

        var readRequest = CreateCachedPlanReadRequest(connection, sql, "storage_mapped_count");
        if (sql.RemembersTableTotal)
        {
            var counted = await ReadTableTotalAsync(connection, readRequest, options.CancellationToken).ConfigureAwait(false);
            RememberLastTotal(query, counted.Basis is null ? null : counted.Total);
            return counted.Total;
        }

        var result = await ExecuteScalarWithPlanHealAsync(readRequest, options.CancellationToken).ConfigureAwait(false);
        var total = Convert.ToInt64(result, CultureInfo.InvariantCulture);
        RememberLastTotal(query, total);
        return total;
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
