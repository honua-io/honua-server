// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime;

namespace Honua.TestKit.Infrastructure;

// Processor time of the whole process, which does not grow while other processes keep the host busy.
// The time the runtime spends compiling is left out.
internal static class ProcessorTime
{
    public static (T Result, TimeSpan Used) Measure<T>(Func<T> work)
    {
        var before = ReadUsed();
        var result = work();
        return (result, ReadUsed() - before);
    }

    public static async Task<(T Result, TimeSpan Used)> MeasureAsync<T>(Func<Task<T>> work)
    {
        var before = ReadUsed();
        var result = await work();
        return (result, ReadUsed() - before);
    }

    private static TimeSpan ReadUsed() => Environment.CpuUsage.TotalTime - JitInfo.GetCompilationTime();
}
