// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Tests.Features.Edit;

public sealed class CommittedEditReadbackTests
{
    [UnitTest]
    public async Task ReadOrFallbackAsync_WhenReadThrows_ReturnsFallbackAndRecordsActivityException()
    {
        using var activity = new Activity("edit.readback.test").Start();
        var failure = new InvalidOperationException("post-commit readback query failed");

        var result = await CommittedEditReadback.ReadOrFallbackAsync<string>(
            () => Task.FromException<string>(failure),
            "fallback-value");

        result.Should().Be("fallback-value");
        activity.GetTagItem("honua.edit.readback_failed").Should().Be(true);
        activity.Events.Should().Contain(evt =>
            evt.Name == "exception"
            && evt.Tags.Any(tag => tag.Key == "exception.message"
                                   && string.Equals(tag.Value?.ToString(), failure.Message, StringComparison.Ordinal)));
    }

    [UnitTest]
    public async Task ReadOrFallbackAsync_WhenReadThrowsWithLogger_LogsWarningAndReturnsFallback()
    {
        var logger = new RecordingLogger();
        var failure = new InvalidOperationException("readback failed");

        var result = await CommittedEditReadback.ReadOrFallbackAsync<string>(
            () => Task.FromException<string>(failure),
            "fallback-value",
            logger);

        result.Should().Be("fallback-value");
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && ReferenceEquals(entry.Exception, failure));
    }

    [UnitTest]
    public async Task ReadOrFallbackAsync_WhenCancelled_ReturnsFallbackWithoutRecordingFailure()
    {
        using var activity = new Activity("edit.readback.cancel").Start();
        var logger = new RecordingLogger();

        var result = await CommittedEditReadback.ReadOrFallbackAsync<string>(
            () => Task.FromException<string>(new OperationCanceledException()),
            "fallback-value",
            logger);

        result.Should().Be("fallback-value");
        activity.GetTagItem("honua.edit.readback_failed").Should().BeNull();
        activity.Events.Should().BeEmpty();
        logger.Entries.Should().BeEmpty();
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }
}
