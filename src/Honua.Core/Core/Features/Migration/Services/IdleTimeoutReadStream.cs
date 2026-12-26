// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.IO;

namespace Honua.Core.Features.Migration.Services;

// Cancels an individual read if an upstream source stops sending bytes for the configured idle window.
internal sealed class IdleTimeoutReadStream : DelegatingStream
{
    private readonly TimeSpan _idleTimeout;

    public IdleTimeoutReadStream(Stream inner, TimeSpan idleTimeout)
        : base(inner)
    {
        if (idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout), idleTimeout, "Idle timeout must be positive.");
        }

        _idleTimeout = idleTimeout;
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
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(_idleTimeout);
        try
        {
            return await Inner.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (idleCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException(
                $"Migration source stopped sending data for {_idleTimeout.TotalSeconds:0.#} seconds.",
                new TimeoutException("Timed out waiting for response data from the migration source.", ex));
        }
    }
}
