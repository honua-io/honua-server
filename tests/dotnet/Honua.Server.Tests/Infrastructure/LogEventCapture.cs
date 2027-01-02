// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Infrastructure;

internal sealed record CapturedLogEvent(LogLevel Level, string Category, Exception? Exception)
{
    internal EventId EventId { get; init; }

    internal required IReadOnlyDictionary<string, object?> Properties { get; init; }
}

internal sealed class LogEventCapture : ILoggerProvider
{
    internal ConcurrentQueue<CapturedLogEvent> Events { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(Events, categoryName);

    public void Dispose()
    {
    }

    private sealed class CaptureLogger(ConcurrentQueue<CapturedLogEvent> events, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (name, value) in state as IEnumerable<KeyValuePair<string, object?>> ?? [])
            {
                properties[name] = value;
            }

            events.Enqueue(new CapturedLogEvent(logLevel, category, exception)
            {
                EventId = eventId,
                Properties = properties,
            });
        }
    }
}
