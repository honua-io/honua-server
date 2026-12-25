// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Runtime;
using FluentAssertions;

namespace Honua.TestKit.Infrastructure;

// Cancels a request while it computes and checks that the computation ends, whether or not the caller
// has already been answered. The CPU time is that of the whole process, so tests that use this belong
// in a collection with DisableParallelization.
public static class CancelledRequest
{
    private static readonly TimeSpan _timeToStart = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan _longestStart = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _workBeforeCancelling = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan _timeToStop = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _sample = TimeSpan.FromMilliseconds(250);

    // The share of one processor above which a request counts as computing.
    private const double ComputingShare = 0.5;

    // Other work of the test process can fill one sample. A computation that goes on fills them all.
    private const int MostSamples = 4;

    public static async Task AssertStopsWorkAsync(Func<CancellationToken, Task> request)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var cancellation = new CancellationTokenSource();
        var before = ProcessorTime();
        var running = Task.Run(() => request(cancellation.Token), CancellationToken.None);
        await Task.Delay(_timeToStart, CancellationToken.None);
        await WaitForWorkAsync(before);
        running.IsCompleted.Should().BeFalse("the request must still be computing when it is cancelled");

        await cancellation.CancelAsync();
        await Task.Delay(_timeToStop, CancellationToken.None);

        (await LowestProcessorShareAsync()).Should().BeLessThan(ComputingShare, "a cancelled request must stop computing");
        var act = () => running.WaitAsync(_timeToStop, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>("a cancelled request must not be answered");
    }

    // On a busy machine the request may get little processor time at first.
    private static async Task WaitForWorkAsync(TimeSpan before)
    {
        var waited = Stopwatch.StartNew();
        while (ProcessorTime() - before < _workBeforeCancelling)
        {
            waited.Elapsed.Should().BeLessThan(_longestStart, "the request must be computing when it is cancelled");
            await Task.Delay(_sample, CancellationToken.None);
        }
    }

    private static async Task<double> LowestProcessorShareAsync()
    {
        var lowest = double.MaxValue;
        for (var sample = 0; sample < MostSamples && lowest >= ComputingShare; sample++)
        {
            lowest = Math.Min(lowest, await ProcessorShareAsync());
        }

        return lowest;
    }

    private static async Task<double> ProcessorShareAsync()
    {
        var before = ProcessorTime();
        var elapsed = Stopwatch.StartNew();
        await Task.Delay(_sample, CancellationToken.None);
        return (ProcessorTime() - before) / elapsed.Elapsed;
    }

    // The runtime can go on compiling in the background for more than a second, which is no work of the request.
    private static TimeSpan ProcessorTime()
    {
        using var process = Process.GetCurrentProcess();
        return process.TotalProcessorTime - JitInfo.GetCompilationTime();
    }
}
