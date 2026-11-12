// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Server.Tests.Hosting;

internal sealed record RefusedBootRun(bool Exited, int? ExitCode, string Output)
{
    private const int TailLength = 4000;

    private static readonly TimeSpan ExitTimeout = TimeSpan.FromMinutes(4);

    public string Tail => Output.Length <= TailLength ? Output : Output[^TailLength..];

    public static async Task<RefusedBootRun> StartAsync(ProcessStartInfo start)
    {
        using var process = new Process { StartInfo = start };
        if (!process.Start())
        {
            throw new InvalidOperationException("The server process did not start.");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(ExitTimeout);
        var exited = true;
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            exited = false;
            process.Kill(entireProcessTree: true);
        }

        var output = await stdoutTask.ConfigureAwait(false) + await stderrTask.ConfigureAwait(false);
        return new RefusedBootRun(exited, exited ? process.ExitCode : null, output);
    }
}
