// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Oracle.Features.FeatureStore.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Oracle.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OracleWave18AuditTests
{
    private const int LayerId = 42;

    private static OracleLayerMapping BuildMapping(string column = "SHAPE")
        => OracleLayerMapping.FromStorage(
            LayerId,
            new LayerStorageMapping(
                TableName: "PARCELS",
                SchemaName: "GIS",
                PrimaryKeyColumn: "OBJECTID",
                GeometryColumn: column,
                StorageSrid: 4326));

    [Fact]
    public async Task EnsureStandardSpatialAsync_FirstCallerCancels_SecondCallerStillSucceeds()
    {
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new BlockingProbe(probeEntered, releaseProbe);
        var guard = new OracleSpatialGuard(probe, NullLogger<OracleSpatialGuard>.Instance);
        var mapping = BuildMapping();

        using var ctsA = new CancellationTokenSource();
        var taskA = guard.EnsureStandardSpatialAsync(mapping, dataConnection: null, ctsA.Token);
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var taskB = guard.EnsureStandardSpatialAsync(mapping, dataConnection: null, CancellationToken.None);
        ctsA.Cancel();

        await Assert.ThrowsAsync<TaskCanceledException>(() => taskA);
        Assert.False(probe.ObservedToken.CanBeCanceled);

        releaseProbe.SetResult();
        await taskB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, probe.Calls);

        // Subsequent call reuses the healthy cached probe result instead of re-probing.
        await guard.EnsureStandardSpatialAsync(mapping, dataConnection: null, CancellationToken.None);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public void OracleSpatialMetadataProbe_UsesBoundedCommandTimeout()
    {
        Assert.InRange(OracleSpatialMetadataProbe.DefaultCommandTimeoutSeconds, 1, 120);
    }

    [Fact]
    public void BuildSelectQuery_DistinctOrderByAmbiguousCaseVariant_ThrowsArgumentException()
    {
        var mapping = BuildMapping();
        var query = new FeatureQuery
        {
            Distinct = true,
            Limit = 10,
            OutFields = ["Name", "name"],
            OrderBy = [OrderByClause.Asc("NAME")],
        };

        var ex = Assert.Throws<ArgumentException>(() =>
            OracleFeatureQueryBuilder.BuildSelectQuery(mapping, query, ["Name", "name"]));

        Assert.Contains("ambiguously", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class BlockingProbe(
        TaskCompletionSource entered,
        TaskCompletionSource release) : IOracleSpatialMetadataProbe
    {
        public int Calls { get; private set; }
        public CancellationToken ObservedToken { get; private set; }

        public async Task<string?> GetGeometryColumnTypeAsync(
            OracleLayerMapping mapping,
            DataConnection? dataConnection,
            CancellationToken cancellationToken)
        {
            Calls++;
            ObservedToken = cancellationToken;
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return "SDO_GEOMETRY";
        }

        public Task<IReadOnlyList<string>> GetArcSdeVersioningColumnsAsync(
            OracleLayerMapping mapping,
            DataConnection? dataConnection,
            CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
