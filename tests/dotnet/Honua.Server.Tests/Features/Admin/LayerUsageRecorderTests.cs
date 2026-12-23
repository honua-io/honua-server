// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Server.Features.Admin.LayerUsage;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerUsageRecorderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public async Task Record_BeforeAFlush_LeavesTheStoreUntouched()
    {
        var store = new SwitchableStore();
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);

        usage.Recorder.Record(Sample("parcels"));

        store.AppendCalls.Should().Be(0);
        (await usage.ReadRecordedAsync()).Should().ContainSingle();
    }

    [UnitTest]
    public async Task FlushAsync_AfterAStoreFailure_StoresTheSameSamplesOnceInOrder()
    {
        var store = new SwitchableStore { Failing = true };
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        usage.Recorder.Record(Sample("first"));
        await usage.Recorder.FlushAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("second"));

        store.Failing = false;
        var stored = await usage.ReadRecordedAsync();

        stored.Select(static record => record.LayerIds[0]).Should().Equal("first", "second");
        usage.Recorder.DroppedCount.Should().Be(0);
    }

    [UnitTest]
    public async Task FlushAsync_BatchThatIsNeverAccepted_IsGivenUpSoLaterSamplesAreStored()
    {
        var store = new SwitchableStore { RejectedLayer = "poison" };
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        for (var i = 0; i < LayerUsageRecorder.BatchSize; i++)
        {
            usage.Recorder.Record(Sample("poison"));
        }

        usage.Recorder.Record(Sample("parcels"));
        await usage.Recorder.FlushAsync(CancellationToken.None);
        usage.Clock.Advance(LayerUsageRecorder.GiveUpAfter - TimeSpan.FromSeconds(1));
        await usage.Recorder.FlushAsync(CancellationToken.None);
        usage.Recorder.DroppedCount.Should().Be(0);

        usage.Clock.Advance(TimeSpan.FromSeconds(1));
        await usage.Recorder.FlushAsync(CancellationToken.None);

        (await usage.ReadStoredAsync()).Should().ContainSingle(static record => record.LayerIds[0] == "parcels");
        usage.Recorder.DroppedCount.Should().Be(LayerUsageRecorder.BatchSize);
    }

    [UnitTest]
    public async Task FlushAsync_SamplesArrivingDuringTheWrite_WaitForTheNextFlush()
    {
        var store = new SwitchableStore();
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        store.OnAppend = () => usage.Recorder.Record(Sample("late"));
        for (var i = 0; i <= LayerUsageRecorder.BatchSize; i++)
        {
            usage.Recorder.Record(Sample("early"));
        }

        await usage.Recorder.FlushAsync(CancellationToken.None);

        store.AppendCalls.Should().Be(2);
        (await usage.ReadStoredAsync()).Should().HaveCount(LayerUsageRecorder.BatchSize + 2);
    }

    [UnitTest]
    public async Task Record_FullBuffer_DropsTheNewSamplesAndCountsThem()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now);
        for (var i = 0; i < LayerUsageRecorder.BufferCapacity + 3; i++)
        {
            usage.Recorder.Record(Sample("parcels"));
        }

        usage.Recorder.DroppedCount.Should().Be(3);
        (await usage.ReadRecordedAsync()).Should().HaveCount(LayerUsageRecorder.BufferCapacity);
    }

    [UnitTest]
    public async Task Record_HalfFullBuffer_IsWrittenBeforeTheNextTick()
    {
        var store = new SwitchableStore();
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        await usage.Recorder.StartAsync(CancellationToken.None);

        for (var i = 0; i < LayerUsageRecorder.EarlyFlushCount; i++)
        {
            usage.Recorder.Record(Sample("parcels"));
        }

        await store.WaitForAppendAsync(static () => { });
        await usage.Recorder.StopAsync(CancellationToken.None);
        (await usage.ReadStoredAsync()).Should().HaveCount(LayerUsageRecorder.EarlyFlushCount);
    }

    [UnitTest]
    public async Task Record_HalfFullBufferWhileTheStoreFails_LeavesTheRetryToTheTimer()
    {
        var store = new SwitchableStore { Failing = true };
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        usage.Recorder.Record(Sample("first"));
        await usage.Recorder.FlushAsync(CancellationToken.None);
        for (var i = 0; i < LayerUsageRecorder.EarlyFlushCount * 2 - 1; i++)
        {
            usage.Recorder.Record(Sample("parcels"));
        }

        await usage.Recorder.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        store.AppendCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task StopAsync_WithSamplesStillBuffered_StoresThem()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now);
        await usage.Recorder.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));

        await usage.Recorder.StopAsync(CancellationToken.None);

        (await usage.ReadStoredAsync()).Should().ContainSingle();
    }

    [UnitTest]
    public async Task StopAsync_WhenTheStoreIsDown_CountsTheSamplesItCouldNotStore()
    {
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, new SwitchableStore { Failing = true });
        await usage.Recorder.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));

        await usage.Recorder.StopAsync(CancellationToken.None);

        usage.Recorder.DroppedCount.Should().Be(1);
    }

    [UnitTest]
    public async Task StopAsync_DuringAWrite_StoresTheInterruptedBatchOnce()
    {
        var store = new SwitchableStore { HangingAppends = 1 };
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        await usage.Recorder.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));
        await store.WaitForAppendAsync(() => usage.Clock.Advance(LayerUsageRecorder.FlushInterval));

        await usage.Recorder.StopAsync(CancellationToken.None);

        store.AppendCalls.Should().Be(2);
        (await usage.ReadStoredAsync()).Should().ContainSingle();
        usage.Recorder.DroppedCount.Should().Be(0);
    }

    [UnitTest]
    public async Task StopAsync_WhenTheStoreHangs_EndsWithinItsLimitAndReportsTheSamplesLeft()
    {
        await using var usage = new LayerUsageHarness(
            new LayerUsageOptions(), Now, new SwitchableStore { HangingAppends = int.MaxValue });
        usage.Recorder.ShutdownWriteLimit = TimeSpan.FromMilliseconds(200);
        await usage.Recorder.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));

        await usage.Recorder.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        usage.Recorder.DroppedCount.Should().Be(1);
    }

    [UnitTest]
    public async Task StopAsync_WhenTheStoreIgnoresCancellation_StillEndsWithinItsLimit()
    {
        using var release = new ManualResetEventSlim();
        var store = new SwitchableStore { OnAppend = () => release.Wait(TimeSpan.FromMinutes(1)) };
        await using var usage = new LayerUsageHarness(new LayerUsageOptions(), Now, store);
        usage.Recorder.ShutdownWriteLimit = TimeSpan.FromMilliseconds(200);
        await usage.Recorder.StartAsync(CancellationToken.None);
        usage.Recorder.Record(Sample("parcels"));

        await usage.Recorder.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        usage.Recorder.DroppedCount.Should().Be(1);
        release.Set();
    }

    [UnitTest]
    public async Task GetRollupAsync_MoreLayersThanTheLimit_SaysTheListIsCut()
    {
        var store = new InMemoryLayerUsageStore();
        await store.AppendAsync([Sample("unused") with { LayerIds = [.. Enumerable.Range(0, LayerUsageRollup.MaxLayers + 1).Select(static id => $"{id}")] }]);

        var rollup = await store.GetRollupAsync(new LayerUsageWindow(Now, Now));

        rollup.LayersTruncated.Should().BeTrue();
        rollup.Layers.Should().HaveCount(LayerUsageRollup.MaxLayers);
    }

    [UnitTest]
    public void Bound_CallerSuppliedText_RemovesControlCharactersAndNeverSplitsACharacter()
    {
        LayerUsageText.Bound("par\0cel\ns").Should().Be("parcels");
        LayerUsageText.Bound(new string('a', LayerUsageText.MaxLength - 1) + "\U0001F5FA")
            .Should().Be(new string('a', LayerUsageText.MaxLength - 1));
        LayerUsageText.BoundLayerIds([.. Enumerable.Range(0, 500).Select(static id => $"{id}"), "\0"])
            .Should().HaveCount(LayerUsageText.MaxLayersPerRequest);
    }

    private static LayerUsageRecord Sample(string layerId) => LayerUsageHarness.Sample(Now, layerId);

    private sealed class SwitchableStore : ILayerUsageStore
    {
        private readonly InMemoryLayerUsageStore _inner = new();
        private readonly TaskCompletionSource _appendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Failing { get; set; }

        public string? RejectedLayer { get; init; }

        public Action? OnAppend { get; set; }

        public int HangingAppends { get; init; }

        public int AppendCalls { get; private set; }

        public async Task WaitForAppendAsync(Action poke)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!_appendStarted.Task.IsCompleted)
            {
                poke();
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
            }
        }

        public async Task AppendAsync(IReadOnlyList<LayerUsageRecord> records, CancellationToken cancellationToken = default)
        {
            AppendCalls++;
            _appendStarted.TrySetResult();
            OnAppend?.Invoke();
            if (AppendCalls <= HangingAppends)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Failing || records.Any(record => record.LayerIds[0] == RejectedLayer))
            {
                throw new InvalidOperationException("The store refused the batch.");
            }

            await _inner.AppendAsync(records, cancellationToken);
        }

        public Task<int> PruneAsync(LayerUsageRetention retention, CancellationToken cancellationToken = default)
            => _inner.PruneAsync(retention, cancellationToken);

        public Task<LayerUsageRollup> GetRollupAsync(LayerUsageWindow window, CancellationToken cancellationToken = default)
            => _inner.GetRollupAsync(window, cancellationToken);

        public IAsyncEnumerable<LayerUsageRecord> ReadAsync(LayerUsageWindow window, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(window, cancellationToken);
    }
}
