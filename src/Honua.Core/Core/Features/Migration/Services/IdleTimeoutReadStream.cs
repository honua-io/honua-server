// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.IO;

namespace Honua.Core.Features.Migration.Services;

// Cancels an individual read if an upstream source stops sending bytes for the configured idle window.
internal sealed class IdleTimeoutReadStream : DelegatingStream
{
    private readonly TimeSpan _idleTimeout;
    private readonly TimeProvider _timeProvider;

    public IdleTimeoutReadStream(Stream inner, TimeSpan idleTimeout, TimeProvider? timeProvider = null)
        : base(inner)
    {
        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idleTimeout, "Idle timeout must be positive.");
        }

        _idleTimeout = idleTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public override bool CanSeek => false;
    public override bool CanWrite => false;

    // All migration readers call ReadAsync; forward synchronous Read directly to avoid blocking waits.
    public override int Read(byte[] buffer, int offset, int count)
        => Inner.Read(buffer, offset, count);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        using var timerCts = new CancellationTokenSource(_idleTimeout, _timeProvider);
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timerCts.Token);
        try
        {
            return await Inner.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timerCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException(
                $"Migration source stopped sending data for {_idleTimeout.TotalSeconds:0.#} seconds.",
                new TimeoutException("Timed out waiting for response data from the migration source.", ex));
        }
    }
}
