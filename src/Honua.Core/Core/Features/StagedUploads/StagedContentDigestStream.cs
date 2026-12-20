// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Core.Features.StagedUploads;

// Passes the source through while hashing it, so a content store can hand it straight to its writer.
// Reaching the declared size also checks that the source has ended, because a writer that knows the
// size stops reading there and would never see extra bytes. The caller owns the source.
public sealed class StagedContentDigestStream(Stream source, long declaredBytes) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[] _endProbe = new byte[1];
    private bool _sourceEnded;

    public long BytesRead { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => BytesRead;
        set => throw new NotSupportedException();
    }

    public byte[] Digest()
        => _sourceEnded ? _hash.GetCurrentHash() : throw new InvalidOperationException("The content has not been read to its end.");

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = 0;
        if (BytesRead < declaredBytes && !buffer.IsEmpty)
        {
            var window = buffer[..Window(buffer.Length)];
            read = Accept(window[..source.Read(window)]);
        }

        if (BytesRead == declaredBytes && !_sourceEnded)
        {
            AcceptEnd(source.Read(_endProbe));
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = 0;
        if (BytesRead < declaredBytes && !buffer.IsEmpty)
        {
            var window = buffer[..Window(buffer.Length)];
            var received = await source.ReadAsync(window, cancellationToken).ConfigureAwait(false);
            read = Accept(window.Span[..received]);
        }

        if (BytesRead == declaredBytes && !_sourceEnded)
        {
            AcceptEnd(await source.ReadAsync(_endProbe, cancellationToken).ConfigureAwait(false));
        }

        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }

    private int Window(int requested) => (int)Math.Min(requested, declaredBytes - BytesRead);

    private int Accept(ReadOnlySpan<byte> read)
    {
        if (read.IsEmpty)
        {
            throw SizeMismatch();
        }

        _hash.AppendData(read);
        BytesRead += read.Length;
        return read.Length;
    }

    private void AcceptEnd(int extraBytes)
    {
        if (extraBytes != 0)
        {
            throw SizeMismatch();
        }

        _sourceEnded = true;
    }

    private static StagedUploadException SizeMismatch()
        => new(StagedUploadFailure.SizeMismatch, "The content does not have the declared size.");
}
