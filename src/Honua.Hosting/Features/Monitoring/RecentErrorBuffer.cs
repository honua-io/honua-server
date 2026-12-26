// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal sealed class RecentErrorBuffer
{
    private readonly int _capacity;
    private readonly string _instanceId;
    private readonly object _lock = new();
    private readonly Queue<RecentErrorEntry> _entries = new();

    public RecentErrorBuffer(IOptions<RecentErrorBufferOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _capacity = Math.Max(0, options.Value.Capacity);
        _instanceId = $"{Environment.MachineName}-{Environment.ProcessId}";
    }

    public int Capacity => _capacity;

    public string InstanceId => _instanceId;

    internal Action<RecentErrorEntry>? OnRecorded { get; set; }

    public void Record(HttpContext context, StandardErrorResponse errorResponse)
    {
        if (errorResponse.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            Append(context, errorResponse, RecentErrorClassification.ErrorTypeOf(errorResponse));
        }
    }

    // The title of an OGC exception is its exception code. Client errors are recorded too.
    public void RecordOgcException(HttpContext context, StandardErrorResponse exception)
    {
        if (exception.StatusCode >= StatusCodes.Status400BadRequest)
        {
            Append(context, exception, RecentErrorClassification.ErrorTypeOf(exception.Title, exception.StatusCode));
        }
    }

    private void Append(HttpContext context, StandardErrorResponse errorResponse, string errorType)
    {
        if (_capacity <= 0)
        {
            return;
        }

        var entry = BuildEntry(context, errorResponse, errorType);

        lock (_lock)
        {
            while (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }

        OnRecorded?.Invoke(entry);
    }

    private RecentErrorEntry BuildEntry(
        HttpContext context,
        StandardErrorResponse errorResponse,
        string errorType)
    {
        var message = RecentErrorSanitizer.Sanitize(errorResponse.Detail);
        if (string.IsNullOrWhiteSpace(message))
        {
            message = RecentErrorSanitizer.Sanitize(errorResponse.Title);
        }

        var activity = Activity.Current;
        var layerTag = activity?.GetTagItem("honua.layer.id")?.ToString();
        string[]? layerIds = string.IsNullOrWhiteSpace(layerTag) ? null : [layerTag];
        return new RecentErrorEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            InstanceId = _instanceId,
            CorrelationId = string.IsNullOrWhiteSpace(context.TraceIdentifier) ? "unknown" : context.TraceIdentifier,
            Path = RedactRequestPath(context),
            StatusCode = errorResponse.StatusCode,
            Message = message,
            ErrorType = errorType,
            RouteTemplate = RecentErrorClassification.RouteTemplateOf(context),
            Protocol = activity?.GetTagItem("honua.protocol")?.ToString(),
            Operation = activity?.GetTagItem("honua.operation")?.ToString(),
            Service = activity?.GetTagItem("honua.service.id")?.ToString(),
            LayerIds = layerIds,
            ExceptionType = errorResponse.ExceptionType?.FullName ?? errorResponse.ExceptionType?.Name,
        };
    }

    public void RecordSeed(RecentErrorEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (_capacity <= 0)
        {
            return;
        }

        lock (_lock)
        {
            var retained = _entries
                .Where(existing => !IsSameSeedEntry(existing, entry))
                .TakeLast(Math.Max(0, _capacity - 1))
                .ToArray();

            _entries.Clear();
            foreach (var retainedEntry in retained)
            {
                _entries.Enqueue(retainedEntry);
            }

            while (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }
    }

    public IReadOnlyList<RecentErrorEntry> Snapshot()
    {
        lock (_lock)
        {
            return _entries.Reverse().ToArray();
        }
    }

    private static string RedactRequestPath(HttpContext context)
        => context.Request.Path.HasValue
            ? CredentialPathRedaction.Redact(context.Request.Path.Value)
            : string.Empty;

    private static bool IsSameSeedEntry(RecentErrorEntry left, RecentErrorEntry right)
        => string.Equals(left.CorrelationId, right.CorrelationId, StringComparison.Ordinal) &&
           string.Equals(left.Path, right.Path, StringComparison.Ordinal) &&
           left.StatusCode == right.StatusCode &&
           string.Equals(left.Message, right.Message, StringComparison.Ordinal);
}
