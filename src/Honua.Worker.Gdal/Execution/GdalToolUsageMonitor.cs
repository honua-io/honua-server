// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;

namespace Honua.Worker.Gdal.Execution;

// Samples a native tool while it runs and reports how it ended to the running dispatch.
internal static class GdalToolUsageMonitor
{
    private static readonly TimeSpan FirstSampleDelay = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan LongestSampleDelay = TimeSpan.FromMilliseconds(500);
    private static readonly EnumerationOptions ScratchFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    // A containerized tool has no process of its own here, so only its scratch use is observed.
    public static async Task<GdalCommandResult> ObserveAsync(
        Task<GdalCommandResult> toolRun, string workspace, Process? process = null)
    {
        if (RasterExecutionRecorder.Current is not { } recorder)
        {
            return await toolRun.ConfigureAwait(false);
        }

        // The kernel keeps the peak for us, but only until the tool exits: sample densely at first
        // so that a short run is seen, then back off.
        for (var delay = FirstSampleDelay; !toolRun.IsCompleted; delay = Min(delay * 2, LongestSampleDelay))
        {
            ObservePeakRss(recorder, process);
            ObserveScratch(recorder, workspace);
            await ((Task)toolRun).WaitAsync(delay).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        ObserveScratch(recorder, workspace);
        try
        {
            var result = await toolRun.ConfigureAwait(false);
            recorder.ObserveToolResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            // An operator cancellation ends here too; the dispatcher then reports the job as cancelled.
            recorder.ObserveToolTimeLimit();
            throw;
        }
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private static void ObservePeakRss(RasterExecutionRecorder recorder, Process? process)
    {
        if (process is null || !OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            foreach (var line in File.ReadLines($"/proc/{process.Id.ToString(CultureInfo.InvariantCulture)}/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    var kibibytes = line.AsSpan("VmHWM:".Length).Trim().TrimEnd("kB").Trim();
                    recorder.ObservePeakRss(long.Parse(kibibytes, CultureInfo.InvariantCulture) * 1024);
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The tool exited between the check and the read.
        }
    }

    private static void ObserveScratch(RasterExecutionRecorder recorder, string workspace)
    {
        try
        {
            recorder.ObserveScratch(new DirectoryInfo(workspace).EnumerateFiles("*", ScratchFiles).Sum(LengthOf));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The workspace is not readable now; the next sample can still succeed.
        }
    }

    private static long LengthOf(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }
}
