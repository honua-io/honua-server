// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Honua.TestKit.Helpers;

public sealed record RecordedLogEntry
{
    public required LogLevel Level { get; init; }

    public required EventId EventId { get; init; }

    public required string Message { get; init; }

    public Exception? Exception { get; init; }

    public object? State { get; init; }
}

public class RecordingLogger : ILogger
{
    private static readonly IDisposable NoopScope = new EmptyScope();
    private readonly ConcurrentQueue<RecordedLogEntry> _entries = new();

    public LogLevel MinimumLevel { get; init; } = LogLevel.Trace;

    public IReadOnlyList<RecordedLogEntry> Entries => _entries.ToArray();

    public IReadOnlyList<string> Messages => _entries.Select(static entry => entry.Message).ToArray();

    public void Clear() => _entries.Clear();

    public IDisposable BeginScope<TState>(TState state)
        where TState : notnull => NoopScope;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= MinimumLevel;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(formatter);
        var message = formatter(state, exception);
        _entries.Enqueue(new RecordedLogEntry
        {
            Level = logLevel,
            EventId = eventId,
            Message = message,
            Exception = exception,
            State = state,
        });
    }

    private sealed class EmptyScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

public sealed class RecordingLogger<T> : RecordingLogger, ILogger<T>;
