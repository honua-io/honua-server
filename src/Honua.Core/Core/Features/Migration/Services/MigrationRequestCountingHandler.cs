// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Migration.Services;

public static class MigrationMetricsAmbient
{
    private static readonly AsyncLocal<MigrationRunMetricsRecorder?> CurrentRecorder = new();

    public static MigrationRunMetricsRecorder? Current => CurrentRecorder.Value;

    public static Scope PushRecorder(MigrationRunMetricsRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        var previous = CurrentRecorder.Value;
        CurrentRecorder.Value = recorder;
        return new Scope(previous);
    }

    public readonly struct Scope : IDisposable
    {
        private readonly MigrationRunMetricsRecorder? _previous;

        internal Scope(MigrationRunMetricsRecorder? previous)
        {
            _previous = previous;
        }

        public void Dispose() => CurrentRecorder.Value = _previous;
    }
}

// Mounted inside the resilience pipeline so each physical retry is counted, not only the logical operation.
public sealed partial class MigrationRequestCountingHandler : DelegatingHandler
{
    private static readonly HttpRequestOptionsKey<int> AttemptCountKey = new("Honua.Migration.RequestAttemptCount");
    private readonly ILogger<MigrationRequestCountingHandler> _logger;

    public MigrationRequestCountingHandler(ILogger<MigrationRequestCountingHandler> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var recorder = MigrationMetricsAmbient.Current;
        TrackRetryAttempt(request, recorder);

        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Count the request even when it failed at the transport layer — the source still saw the load.
            if (recorder is not null)
            {
                RecordSafely(() => recorder.RecordSourceRequest(), _logger);
            }

            throw;
        }

        if (recorder is not null)
        {
            await RecordResponseMetricsAsync(response, recorder, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private void TrackRetryAttempt(HttpRequestMessage request, MigrationRunMetricsRecorder? recorder)
    {
        var isRetry = request.Options.TryGetValue(AttemptCountKey, out var priorAttempts) && priorAttempts > 0;
        request.Options.Set(AttemptCountKey, priorAttempts + 1);
        if (recorder is not null && isRetry)
        {
            RecordSafely(() => recorder.RecordRetry(), _logger);
        }
    }

    private async Task RecordResponseMetricsAsync(
        HttpResponseMessage response,
        MigrationRunMetricsRecorder recorder,
        CancellationToken cancellationToken)
    {
        var knownContentLength = TryReadKnownContentLength(response);
        if (knownContentLength is { } bytesRead)
        {
            RecordSafely(() => recorder.RecordSourceRequest(count: 1, bytesRead: bytesRead), _logger);
            return;
        }

        RecordSafely(() => recorder.RecordSourceRequest(count: 1, bytesRead: 0), _logger);
        if (response.Content is null)
        {
            return;
        }

        var originalContent = response.Content;
        var innerStream = await originalContent.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var wrappedContent = new StreamContent(new CountingReadStream(innerStream, recorder, _logger));
        foreach (var header in originalContent.Headers)
        {
            wrappedContent.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = wrappedContent;
    }

    private static long? TryReadKnownContentLength(HttpResponseMessage response)
    {
        if (response.Content is null)
        {
            return 0;
        }

        var headerLength = response.Content.Headers.ContentLength;
        return headerLength is { } value ? Math.Max(0L, value) : null;
    }

    private static void RecordSafely(Action record, ILogger logger)
    {
        try
        {
            record();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: metrics recording must never affect the live import
            // path — log and continue rather than let a recorder failure fault the response.
            LogRecordFailure(logger, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Failed to record migration source request metric; continuing without metric attribution.")]
    private static partial void LogRecordFailure(ILogger logger, Exception exception);

    private sealed class CountingReadStream(Stream inner, MigrationRunMetricsRecorder recorder, ILogger logger) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var bytesRead = inner.Read(buffer, offset, count);
            RecordBytes(bytesRead);
            return bytesRead;
        }

        public override int Read(Span<byte> buffer)
        {
            var bytesRead = inner.Read(buffer);
            RecordBytes(bytesRead);
            return bytesRead;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var bytesRead = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            RecordBytes(bytesRead);
            return bytesRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Close()
        {
            inner.Close();
            base.Close();
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private void RecordBytes(int bytesRead)
        {
            if (bytesRead > 0)
            {
                RecordSafely(() => recorder.RecordBytesRead(bytesRead), logger);
            }
        }
    }
}
