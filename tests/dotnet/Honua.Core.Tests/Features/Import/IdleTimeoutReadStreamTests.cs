// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;

namespace Honua.Core.Tests.Features.Import;

public sealed class IdleTimeoutReadStreamTests
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    [UnitTest]
    public async Task ReadAsync_WhenUpstreamStalls_ThrowsHttpRequestExceptionWithTimeoutInner()
    {
        var timeProvider = new ManualTimeProvider();
        await using var inner = ScriptedStream.Stalling([Encoding.UTF8.GetBytes("ab")]);
        await using var stream = new IdleTimeoutReadStream(inner, IdleTimeout, timeProvider);

        var buffer = new byte[16];
        var first = await stream.ReadAsync(buffer);
        first.Should().Be(2);

        var readTask = stream.ReadAsync(buffer).AsTask();
        await inner.StallEntered.WaitAsync(TimeSpan.FromSeconds(5));
        timeProvider.Advance(IdleTimeout);

        var act = async () => await readTask;
        var thrown = await act.Should().ThrowAsync<HttpRequestException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [UnitTest]
    public async Task ReadAsync_WhenChunksArriveWithinIdleWindow_CompletesAcrossTotalDuration()
    {
        var timeProvider = new ManualTimeProvider();
        var start = timeProvider.GetUtcNow();
        var chunks = new[]
        {
            Encoding.UTF8.GetBytes("one-"),
            Encoding.UTF8.GetBytes("two-"),
            Encoding.UTF8.GetBytes("three-"),
            Encoding.UTF8.GetBytes("four")
        };
        await using var inner = ScriptedStream.Finite(chunks, () => timeProvider.Advance(TimeSpan.FromSeconds(20)));
        await using var stream = new IdleTimeoutReadStream(inner, IdleTimeout, timeProvider);
        using var output = new MemoryStream();

        await stream.CopyToAsync(output);

        Encoding.UTF8.GetString(output.ToArray()).Should().Be("one-two-three-four");
        (timeProvider.GetUtcNow() - start).Should().Be(TimeSpan.FromSeconds(80));
    }

    [UnitTest]
    public async Task MigrationHttpContentReader_WhenBodyStalls_ThrowsHttpRequestExceptionWithTimeoutInner()
    {
        var timeProvider = new ManualTimeProvider();
        await using var body = ScriptedStream.Stalling([Encoding.UTF8.GetBytes("{\"ok\":")]);
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        };

        var readTask = MigrationHttpContentReader.ReadStringWithLimitAsync(
            response,
            new MigrationContentReadLimits
            {
                MaxBytes = MigrationHttpContentReader.DefaultMaxResponseBytes,
                IdleTimeout = IdleTimeout,
                TimeProvider = timeProvider
            },
            CancellationToken.None);
        await body.StallEntered.WaitAsync(TimeSpan.FromSeconds(5));
        timeProvider.Advance(IdleTimeout);

        var act = async () => await readTask;
        var thrown = await act.Should().ThrowAsync<HttpRequestException>();
        thrown.Which.InnerException.Should().BeOfType<TimeoutException>();
    }

    [UnitTest]
    public async Task ReadAsync_WhenCallerCancels_PropagatesOperationCanceledException()
    {
        var timeProvider = new ManualTimeProvider();
        await using var inner = ScriptedStream.Stalling([]);
        await using var stream = new IdleTimeoutReadStream(inner, IdleTimeout, timeProvider);
        using var callerCts = new CancellationTokenSource();

        var buffer = new byte[16];
        var readTask = stream.ReadAsync(buffer, callerCts.Token).AsTask();
        await inner.StallEntered.WaitAsync(TimeSpan.FromSeconds(5));
        await callerCts.CancelAsync();

        var act = async () => await readTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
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
        private readonly Action? _beforeChunk;
        private readonly TaskCompletionSource _stallEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _index;

        private ScriptedStream(IReadOnlyList<byte[]> chunks, StreamEndBehavior endBehavior, Action? beforeChunk)
        {
            _chunks = chunks;
            _endBehavior = endBehavior;
            _beforeChunk = beforeChunk;
        }

        public Task StallEntered => _stallEntered.Task;

        public static ScriptedStream Stalling(IReadOnlyList<byte[]> chunks)
            => new(chunks, StreamEndBehavior.Stall, beforeChunk: null);

        public static ScriptedStream Finite(IReadOnlyList<byte[]> chunks, Action beforeChunk)
            => new(chunks, StreamEndBehavior.Complete, beforeChunk: beforeChunk);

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
                _beforeChunk?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                var chunk = _chunks[_index++];
                chunk.CopyTo(buffer);
                return chunk.Length;
            }

            if (_endBehavior == StreamEndBehavior.Stall)
            {
                _stallEntered.TrySetResult();
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = cancellationToken.Register(
                    static (state, token) => ((TaskCompletionSource)state!).TrySetCanceled(token),
                    pending);
                await pending.Task.ConfigureAwait(false);
            }

            return 0;
        }
    }
}
