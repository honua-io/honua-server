// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Core.Features.Infrastructure.Subprocesses;

public sealed class SubprocessOutputCapture : IAsyncDisposable
{
    private const int ChunkChars = 4096;
    private readonly CancellationTokenSource _stop = new();

    public SubprocessOutputCapture(Process process, Action<string> stdout, Action<string> stderr)
    {
        Completion = Task.WhenAll(
            DrainAsync(process.StandardOutput, stdout),
            DrainAsync(process.StandardError, stderr));
    }

    public Task Completion { get; }

    private async Task DrainAsync(StreamReader reader, Action<string> append)
    {
        var buffer = new char[ChunkChars];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), _stop.Token).ConfigureAwait(false)) > 0)
        {
            append(new string(buffer, 0, count));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Disposing a capture interrupts pending reads after process cancellation.
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
