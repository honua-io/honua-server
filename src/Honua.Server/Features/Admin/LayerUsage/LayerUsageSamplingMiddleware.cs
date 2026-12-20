// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

internal sealed class LayerUsageSamplingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILayerUsageStore _store;
    private readonly IOptionsMonitor<LayerUsageOptions> _options;
    private readonly TimeProvider _timeProvider;

    public LayerUsageSamplingMiddleware(
        RequestDelegate next,
        ILayerUsageStore store,
        IOptionsMonitor<LayerUsageOptions> options,
        TimeProvider timeProvider)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!ShouldSample(_options.CurrentValue))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var target = LayerUsageRequestExtractor.TryExtract(context.Request);
        if (target is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        await ExecuteSampledAsync(context, target).ConfigureAwait(false);
    }

    private async Task ExecuteSampledAsync(HttpContext context, LayerUsageTarget target)
    {
        var originalBody = context.Response.Body;
        using var countingBody = new ByteCountingStream(originalBody);
        context.Response.Body = countingBody;
        var started = Stopwatch.GetTimestamp();
        var failed = false;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            context.Response.Body = originalBody;
            var durationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var bytes = countingBody.BytesWritten > 0
                ? countingBody.BytesWritten
                : context.Response.ContentLength ?? 0;
            var statusCode = failed && context.Response.StatusCode < StatusCodes.Status400BadRequest
                ? StatusCodes.Status500InternalServerError
                : context.Response.StatusCode;
            _store.Record(new LayerUsageRecord
            {
                Timestamp = _timeProvider.GetUtcNow(),
                Protocol = target.Protocol,
                Operation = target.Operation,
                Service = target.Service,
                LayerIds = target.LayerIds,
                CallerId = ResolveCallerId(context),
                StatusCode = statusCode,
                Bytes = bytes,
                DurationMs = durationMs,
                Bbox = target.Bbox
            });
        }
    }

    private static string ResolveCallerId(HttpContext context)
    {
        var user = context.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return "anonymous";
        }

        var name = user.Identity.Name
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user.FindFirst("sub")?.Value;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var apiKeyId = user.FindFirst("api_key_id")?.Value;
        return string.IsNullOrWhiteSpace(apiKeyId) ? "authenticated" : $"api-key:{apiKeyId}";
    }

    private static bool ShouldSample(LayerUsageOptions options)
    {
        if (!options.Enabled || options.SampleRate <= 0)
        {
            return false;
        }

        return options.SampleRate >= 1.0 || Random.Shared.NextDouble() < options.SampleRate;
    }

    private sealed class ByteCountingStream(Stream inner) : Stream
    {
        public long BytesWritten { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            BytesWritten += count;
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            BytesWritten += buffer.Length;
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            BytesWritten += count;
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            BytesWritten += buffer.Length;
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
