// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Infrastructure;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure;

public sealed class BufferedBatchWriterTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static BufferedBatchWriterOptions DefaultOptions => new()
    {
        BufferCapacity = 10,
        EarlyFlushCount = 5,
        BatchSize = 3,
        FlushInterval = TimeSpan.FromSeconds(5),
        GiveUpAfter = TimeSpan.FromMinutes(1),
        ShutdownWriteLimit = TimeSpan.FromSeconds(5),
    };

    [UnitTest]
    public async Task FlushAsync_TransientFailure_RetriesSameBatchInOrderWithoutDrops()
    {
        var clock = new LayerUsageHarness.ManualClock(Now);
        var fail = true;
        var stored = new List<string>();
        var failedEvents = new List<int>();
        var writer = new BufferedBatchWriter<string>(
            (batch, _) =>
            {
                if (fail)
                {
                    throw new InvalidOperationException("db down");
                }

                stored.AddRange(batch);
                return Task.CompletedTask;
            },
            DefaultOptions,
            clock)
        {
            Callbacks = new BufferedBatchWriterCallbacks
            {
                OnBatchFailed = (count, _) => failedEvents.Add(count),
            }
        };

        writer.Enqueue("a");
        await writer.FlushAsync(CancellationToken.None);
        writer.Enqueue("b");
        fail = false;
        await writer.FlushAsync(CancellationToken.None);

        stored.Should().Equal("a", "b");
        writer.DroppedCount.Should().Be(0);
        failedEvents.Should().Equal(1);
    }

    [UnitTest]
    public async Task FlushAsync_PoisonBatchAfterGiveUpAfter_DropsBatchAndStoresLaterItems()
    {
        var clock = new LayerUsageHarness.ManualClock(Now);
        var stored = new List<string>();
        var loggedDrops = new List<long>();
        var writer = new BufferedBatchWriter<string>(
            (batch, _) => batch.Contains("poison")
                ? throw new InvalidOperationException("permanent")
                : StoreBatch(stored, batch),
            DefaultOptions,
            clock)
        {
            Callbacks = new() { OnDroppedToLog = loggedDrops.Add }
        };

        foreach (var item in new[] { "poison", "poison", "poison", "good" })
        {
            writer.Enqueue(item);
        }

        await writer.FlushAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(59));
        await writer.FlushAsync(CancellationToken.None);
        writer.DroppedCount.Should().Be(0);

        clock.Advance(TimeSpan.FromSeconds(1));
        await writer.FlushAsync(CancellationToken.None);

        stored.Should().Equal("good");
        writer.DroppedCount.Should().Be(3);
        loggedDrops.Should().Equal(3);
    }

    private static Task StoreBatch(List<string> target, string[] batch)
    {
        target.AddRange(batch);
        return Task.CompletedTask;
    }

    [UnitTest]
    public async Task Enqueue_FullBuffer_DropsOverflowAndLogsOnFirstAndDoublings()
    {
        var clock = new LayerUsageHarness.ManualClock(Now);
        var loggedDrops = new List<long>();
        var options = DefaultOptions with { BufferCapacity = 2 };
        var writer = new BufferedBatchWriter<string>(
            (_, _) => Task.CompletedTask,
            options,
            clock)
        {
            Callbacks = new BufferedBatchWriterCallbacks
            {
                OnDroppedToLog = loggedDrops.Add,
            }
        };

        for (var i = 0; i < 6; i++)
        {
            writer.Enqueue($"item-{i}");
        }

        await writer.FlushAsync(CancellationToken.None);
        writer.DroppedCount.Should().Be(4);
        loggedDrops.Should().Equal(1, 2, 4);
    }

    [UnitTest]
    public async Task StopAndFlushAsync_WhenWriteHangs_StopsAtLimitAndReportsUnconfirmed()
    {
        var unconfirmed = new List<int>();
        using var release = new ManualResetEventSlim();
        var writer = CreateHangingWriter(release, unconfirmed);
        try
        {
            using var loopCts = new CancellationTokenSource();
            var loop = writer.RunAsync(loopCts.Token);
            writer.Enqueue("pending");
            await writer.StopAndFlushAsync(
                async ct =>
                {
                    await loopCts.CancelAsync();
                    await loop.WaitAsync(ct);
                },
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            writer.DroppedCount.Should().Be(1);
            unconfirmed.Should().Equal(1);
        }
        finally
        {
            release.Set();
        }
    }

    [UnitTest]
    public async Task StopAndFlushAsync_WhenTheLimitCancelsTheStop_ReportsUnconfirmedAndDoesNotThrow()
    {
        var unconfirmed = new List<int>();
        using var release = new ManualResetEventSlim();
        var writer = CreateHangingWriter(release, unconfirmed);
        writer.Enqueue("pending");
        Func<CancellationToken, Task> stopLoop = limit => Task.Delay(Timeout.InfiniteTimeSpan, limit);

        var stopAfterTheLimit = () => writer.StopLoopAndFlushRemainingAsync(stopLoop, new CancellationToken(canceled: true));
        await stopAfterTheLimit.Should().NotThrowAsync();
        await writer.StopAndFlushAsync(stopLoop, CancellationToken.None);

        writer.DroppedCount.Should().Be(1);
        unconfirmed.Should().Equal(1);
    }

    private static BufferedBatchWriter<string> CreateHangingWriter(ManualResetEventSlim release, List<int> unconfirmed)
    {
        var clock = new LayerUsageHarness.ManualClock(Now);
        var options = DefaultOptions with { ShutdownWriteLimit = TimeSpan.FromMilliseconds(150) };
        return new BufferedBatchWriter<string>(
            (_, _) =>
            {
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                return Task.CompletedTask;
            },
            options,
            clock)
        {
            Callbacks = new BufferedBatchWriterCallbacks { OnUnconfirmedAtStop = unconfirmed.Add }
        };
    }
}
