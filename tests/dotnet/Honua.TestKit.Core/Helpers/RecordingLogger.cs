// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Structured log entry captured by <see cref="RecordingLogger"/>.
/// </summary>
public sealed record RecordedLogEntry(
    LogLevel Level,
    EventId EventId,
    string Message,
    Exception? Exception,
    object? State);

/// <summary>
/// Thread-safe <see cref="ILogger"/> test double that records structured log entries and formatted messages.
/// </summary>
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
        _entries.Enqueue(new RecordedLogEntry(logLevel, eventId, message, exception, state));
    }

    private sealed class EmptyScope : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Typed <see cref="ILogger{TCategoryName}"/> variant of <see cref="RecordingLogger"/>.
/// </summary>
public sealed class RecordingLogger<T> : RecordingLogger, ILogger<T>;
