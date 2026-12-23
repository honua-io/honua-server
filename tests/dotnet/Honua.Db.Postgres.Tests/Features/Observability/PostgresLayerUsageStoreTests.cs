// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Observability;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.Tests.Features.Observability;

[Collection("Database")]
public sealed class PostgresLayerUsageStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
    private static readonly LayerUsageWindow Everything = new(Now.AddYears(-1), Now);

    private string _schema = string.Empty;
    private PostgresLayerUsageStore _store = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresLayerUsageStoreTests));
        var sql = await File.ReadAllTextAsync(
            Path.Join(AppContext.BaseDirectory, "Migrations", "293_CreateLayerUsageSamples.sql"));
        await fixture.ExecuteAsync(sql.Replace("$HonuaSchema$", $"\"{_schema}\"", StringComparison.Ordinal));
        _store = OpenStore();
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task AppendAsync_ReadByAnotherStore_ReturnsEveryField()
    {
        var full = Sample(Now, "honua:parcels", "roads") with
        {
            Service = "city",
            CallerId = "key-7",
            CallerType = AuditActorType.ApiKey,
            StatusCode = 503,
            Bbox = "-1,0,1,2",
        };
        var sparse = Sample(Now.AddMinutes(-1), "0") with { Service = null, Bbox = null };

        await _store.AppendAsync([full, sparse]);

        (await ReadAllAsync(OpenStore(), Everything)).Should().BeEquivalentTo(
            [sparse, full], static options => options.WithStrictOrdering());
    }

    [IntegrationTest]
    public async Task AppendAsync_SameBatchTwice_CountsEachSampleOnce()
    {
        LayerUsageRecord[] batch = [Sample(Now, "parcels"), Sample(Now, "parcels")];

        await _store.AppendAsync(batch);
        await _store.AppendAsync(batch);

        (await _store.GetRollupAsync(Everything)).TotalSampledRequests.Should().Be(2);
    }

    [IntegrationTest]
    public async Task GetRollupAsync_GroupsByServiceAndLayerWithinTheWindow()
    {
        await _store.AppendAsync(
        [
            Sample(Now.AddHours(-9), "Parcels") with { Service = "city" },
            Sample(Now.AddHours(-3), "Parcels") with { Service = "city", Bytes = 50, StatusCode = 404 },
            Sample(Now.AddHours(-2), "parcels", "roads") with { Service = "City", Bytes = 100 },
            Sample(Now.AddHours(-1), "roads") with { Service = null, Bytes = 7 },
        ]);

        var rollup = await _store.GetRollupAsync(new LayerUsageWindow(Now.AddHours(-3), Now));

        rollup.TotalSampledRequests.Should().Be(3);
        rollup.OldestSampleAt.Should().Be(Now.AddHours(-3));
        rollup.LayersTruncated.Should().BeFalse();
        rollup.Layers.Select(static layer =>
                (layer.Service?.ToUpperInvariant(), layer.LayerId.ToUpperInvariant(), layer.RequestCount, layer.ErrorCount, layer.TotalBytes, layer.LastSeenAt))
            .Should().Equal(
                ("CITY", "PARCELS", 2L, 1L, 150L, Now.AddHours(-2)),
                (null, "ROADS", 1L, 0L, 7L, Now.AddHours(-1)),
                ("CITY", "ROADS", 1L, 0L, 100L, Now.AddHours(-2)));
    }

    [IntegrationTest]
    public async Task GetRollupAsync_NoSamples_ReportsNoCoverage()
    {
        var rollup = await _store.GetRollupAsync(Everything);

        rollup.TotalSampledRequests.Should().Be(0);
        rollup.OldestSampleAt.Should().BeNull();
        rollup.Layers.Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task GetRollupAsync_MoreLayersThanTheLimit_SaysTheListIsCut()
    {
        await _store.AppendAsync([Sample(Now, [.. Enumerable.Range(0, LayerUsageRollup.MaxLayers + 1).Select(static id => $"{id}")])]);

        var rollup = await _store.GetRollupAsync(Everything);

        rollup.LayersTruncated.Should().BeTrue();
        rollup.Layers.Should().HaveCount(LayerUsageRollup.MaxLayers);
    }

    [IntegrationTest]
    public async Task ReadAsync_MoreThanOnePageAtOneTimestamp_ReturnsEverySampleOnce()
    {
        var batch = Enumerable.Range(0, PostgresLayerUsageStore.ReadPageSize * 2 + 1)
            .Select(static _ => Sample(Now, "parcels")).ToArray();
        await _store.AppendAsync(batch);

        var read = await ReadAllAsync(_store, Everything);

        read.Select(static record => record.SampleId).Should().OnlyHaveUniqueItems()
            .And.BeEquivalentTo(batch.Select(static record => record.SampleId));
    }

    [IntegrationTest]
    public async Task PruneAsync_RemovesExpiredSamplesInMoreThanOneBatch()
    {
        var expired = Enumerable.Range(0, PostgresLayerUsageStore.PruneBatchSize + 1)
            .Select(static _ => Sample(Now.AddDays(-31), "old")).ToArray();
        await _store.AppendAsync(expired);
        await _store.AppendAsync([Sample(Now.AddDays(-30), "kept")]);

        var removed = await _store.PruneAsync(new LayerUsageRetention(Now.AddDays(-30), MaxRows: 100_000));

        removed.Should().Be(expired.Length);
        (await ReadAllAsync(_store, Everything)).Should().ContainSingle(static record => record.LayerIds[0] == "kept");
    }

    [IntegrationTest]
    public async Task PruneAsync_ServersPruningTogether_DeleteEachExpiredSampleOnce()
    {
        const int expired = 3 * PostgresLayerUsageStore.PruneBatchSize;
        await _store.AppendAsync([.. Enumerable.Range(0, expired).Select(static _ => Sample(Now.AddDays(-31), "old"))]);
        var retention = new LayerUsageRetention(Now.AddDays(-30), MaxRows: 100_000);

        var removed = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => OpenStore().PruneAsync(retention)));

        removed.Sum().Should().Be(expired);
        (await ReadAllAsync(_store, Everything)).Should().BeEmpty();
    }

    [IntegrationTest]
    public async Task PruneAsync_OverTheRowLimit_KeepsTheNewestSamples()
    {
        await _store.AppendAsync([.. Enumerable.Range(1, 5).Select(static age => Sample(Now.AddMinutes(-age), $"{age}"))]);

        var removed = await _store.PruneAsync(new LayerUsageRetention(Now.AddDays(-30), MaxRows: 2));

        removed.Should().Be(3);
        (await ReadAllAsync(_store, Everything)).Select(static record => record.LayerIds[0]).Should().Equal("2", "1");
    }

    private PostgresLayerUsageStore OpenStore()
        => new(new TestDatabaseConnectionProvider(fixture.DataSource, () => _schema), _schema);

    private static async Task<LayerUsageRecord[]> ReadAllAsync(PostgresLayerUsageStore store, LayerUsageWindow window)
    {
        var records = new List<LayerUsageRecord>();
        await foreach (var record in store.ReadAsync(window))
        {
            records.Add(record);
        }

        return [.. records];
    }

    private static LayerUsageRecord Sample(DateTimeOffset timestamp, params string[] layerIds) => new()
    {
        Timestamp = timestamp,
        Protocol = "wms",
        Operation = "GetMap",
        LayerIds = layerIds,
        CallerId = "alice",
        StatusCode = 200,
        Bytes = 100,
        DurationMs = 12.5,
    };
}
