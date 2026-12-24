// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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

    public void Record(HttpContext context, StandardErrorResponse errorResponse)
    {
        if (errorResponse.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            Append(context, errorResponse, RecentErrorClassification.ErrorTypeOf(errorResponse));
        }
    }

    public void Record(
        HttpContext context,
        int statusCode,
        string title,
        string detail,
        bool includeClientErrors = false)
    {
        var minimumStatusCode = includeClientErrors
            ? StatusCodes.Status400BadRequest
            : StatusCodes.Status500InternalServerError;
        if (statusCode >= minimumStatusCode)
        {
            Append(
                context,
                new StandardErrorResponse(statusCode, title, detail),
                RecentErrorClassification.ErrorTypeOf(title, statusCode));
        }
    }

    private void Append(HttpContext context, StandardErrorResponse errorResponse, string errorType)
    {
        if (_capacity <= 0)
        {
            return;
        }

        var message = RecentErrorSanitizer.Sanitize(errorResponse.Detail);
        if (string.IsNullOrWhiteSpace(message))
        {
            message = RecentErrorSanitizer.Sanitize(errorResponse.Title);
        }

        var entry = new RecentErrorEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            CorrelationId = string.IsNullOrWhiteSpace(context.TraceIdentifier) ? "unknown" : context.TraceIdentifier,
            Path = RedactRequestPath(context),
            StatusCode = errorResponse.StatusCode,
            Message = message,
            ErrorType = errorType,
            RouteTemplate = RecentErrorClassification.RouteTemplateOf(context)
        };

        lock (_lock)
        {
            while (_entries.Count >= _capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(entry);
        }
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
