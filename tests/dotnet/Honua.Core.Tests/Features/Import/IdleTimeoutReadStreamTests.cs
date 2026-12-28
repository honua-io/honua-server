// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed class IdleTimeoutReadStreamTests
{
    [UnitTest]
    public async Task ReadAsync_WhenUpstreamStalls_ThrowsHttpRequestExceptionWithTimeoutInner()
    {
        await using var inner = ScriptedStream.Stalling([Encoding.UTF8.GetBytes("ab")]);
        await using var stream = new IdleTimeoutReadStream(inner, TimeSpan.FromMilliseconds(150));

        var buffer = new byte[16];
        var first = await stream.ReadAsync(buffer);
        first.Should().Be(2);

        var act = async () => await stream.ReadAsync(buffer);
        var thrown = await act.Should().ThrowAsync<HttpRequestException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [UnitTest]
    public async Task ReadAsync_WhenChunksArriveWithinIdleWindow_CompletesAcrossTotalDuration()
    {
        var chunks = new[]
        {
            Encoding.UTF8.GetBytes("one-"),
            Encoding.UTF8.GetBytes("two-"),
            Encoding.UTF8.GetBytes("three-"),
            Encoding.UTF8.GetBytes("four-"),
            Encoding.UTF8.GetBytes("five")
        };
        // Keep a wide gap between per-chunk delay (200 ms) and idle timeout (800 ms) so
        // scheduler jitter on busy CI hosts never trips the idle timer, while total
        // elapsed time (~1,000 ms) still exceeds the idle window.
        await using var inner = ScriptedStream.Finite(chunks, TimeSpan.FromMilliseconds(200));
        await using var stream = new IdleTimeoutReadStream(inner, TimeSpan.FromMilliseconds(800));
        using var output = new MemoryStream();

        await stream.CopyToAsync(output);

        Encoding.UTF8.GetString(output.ToArray()).Should().Be("one-two-three-four-five");
    }

    [UnitTest]
    public async Task MigrationHttpContentReader_WhenBodyStalls_ThrowsHttpRequestExceptionWithTimeoutInner()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(ScriptedStream.Stalling([Encoding.UTF8.GetBytes("{\"ok\":")]))
        };

        var act = async () => await MigrationHttpContentReader.ReadStringWithLimitAsync(
            response,
            new MigrationContentReadLimits
            {
                MaxBytes = MigrationHttpContentReader.DefaultMaxResponseBytes,
                IdleTimeout = TimeSpan.FromMilliseconds(150)
            },
            CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<HttpRequestException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    private enum StreamEndBehavior
    {
        Complete,
        Stall
    }

    private sealed class ScriptedStream : Stream
    {
        private readonly IReadOnlyList<byte[]> _chunks;
        private readonly StreamEndBehavior _endBehavior;
        private readonly TimeSpan? _delayBetweenChunks;
        private int _index;

        private ScriptedStream(IReadOnlyList<byte[]> chunks, StreamEndBehavior endBehavior, TimeSpan? delayBetweenChunks)
        {
            _chunks = chunks;
            _endBehavior = endBehavior;
            _delayBetweenChunks = delayBetweenChunks;
        }

        public static ScriptedStream Stalling(IReadOnlyList<byte[]> chunks)
            => new(chunks, StreamEndBehavior.Stall, delayBetweenChunks: null);

        public static ScriptedStream Finite(IReadOnlyList<byte[]> chunks, TimeSpan delayBetweenChunks)
            => new(chunks, StreamEndBehavior.Complete, delayBetweenChunks: delayBetweenChunks);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_index < _chunks.Count)
            {
                if (_delayBetweenChunks is { } delay)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                var chunk = _chunks[_index++];
                chunk.CopyTo(buffer);
                return chunk.Length;
            }

            if (_endBehavior == StreamEndBehavior.Stall)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }

            return 0;
        }
    }
}
