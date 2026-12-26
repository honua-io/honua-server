// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Observability;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

internal sealed class LayerUsageSamplingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly LayerUsageRecorder _recorder;
    private readonly IOptionsMonitor<LayerUsageOptions> _options;
    private readonly TimeProvider _timeProvider;

    public LayerUsageSamplingMiddleware(
        RequestDelegate next,
        LayerUsageRecorder recorder,
        IOptionsMonitor<LayerUsageOptions> options,
        TimeProvider timeProvider)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (_options.ReadOrNull() is not { } options || !ShouldSample(options))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        LayerUsageContext.Enable(context);
        var target = LayerUsageRequestExtractor.TryExtract(context.Request);
        if (target is null && !LayerUsageRequestExtractor.CouldServePublishedLayers(context.Request.Path.Value ?? string.Empty))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        await ExecuteSampledAsync(context, target).ConfigureAwait(false);
    }

    private async Task ExecuteSampledAsync(HttpContext context, LayerUsageTarget? extractedTarget)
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
            var target = ResolveTarget(context, extractedTarget);
            if (target is not null)
            {
                var statusCode = failed && context.Response.StatusCode < StatusCodes.Status400BadRequest
                    ? StatusCodes.Status500InternalServerError
                    : context.Response.StatusCode;
                var metrics = new SampleMetrics(
                    countingBody.BytesWritten > 0 ? countingBody.BytesWritten : context.Response.ContentLength ?? 0,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    statusCode);
                RecordSample(context, target, metrics);
            }
        }
    }

    private static LayerUsageTarget? ResolveTarget(HttpContext context, LayerUsageTarget? extractedTarget)
    {
        if (LayerUsageContext.GetObservation(context) is not { } observed)
        {
            return extractedTarget;
        }

        return new LayerUsageTarget
        {
            Protocol = observed.Protocol,
            Operation = observed.Operation,
            Service = observed.Service ?? extractedTarget?.Service,
            LayerIds = observed.LayerIds,
            Bbox = observed.Bbox ?? extractedTarget?.Bbox
        };
    }

    private readonly record struct SampleMetrics(long Bytes, double DurationMs, int StatusCode);

    private void RecordSample(HttpContext context, LayerUsageTarget target, SampleMetrics metrics)
    {
        var layerIds = LayerUsageText.BoundLayerIds(target.LayerIds);
        if (layerIds.Length == 0)
        {
            return;
        }

        var callerId = AuditContextResolver.ResolveActor(context, out AuditActorType callerType);
        _recorder.Record(new LayerUsageRecord
        {
            Timestamp = _timeProvider.GetUtcNow(),
            Protocol = target.Protocol,
            Operation = LayerUsageText.Bound(target.Operation),
            Service = LayerUsageText.BoundOrNull(target.Service),
            LayerIds = layerIds,
            CallerId = LayerUsageText.Bound(callerId),
            CallerType = callerType,
            StatusCode = metrics.StatusCode,
            Bytes = metrics.Bytes,
            DurationMs = metrics.DurationMs,
            Bbox = LayerUsageText.BoundOrNull(target.Bbox)
        });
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
