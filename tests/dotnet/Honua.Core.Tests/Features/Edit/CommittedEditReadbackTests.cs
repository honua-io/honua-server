// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NSubstitute;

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
                                   && tag.Value != null
                                   && string.Equals(tag.Value.ToString(), failure.Message, StringComparison.Ordinal)));
    }

    [UnitTest]
    public async Task ReadOrFallbackAsync_WhenReadThrowsWithLogger_LogsWarningAndReturnsFallback()
    {
        var logger = CreateEnabledLogger();
        var failure = new InvalidOperationException("readback failed");

        var result = await CommittedEditReadback.ReadOrFallbackAsync<string>(
            () => Task.FromException<string>(failure),
            "fallback-value",
            logger);

        result.Should().Be("fallback-value");
        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(id => id.Id == 7634),
            Arg.Any<object>(),
            failure,
            Arg.Any<Func<object, Exception?, string>>());
    }

    [UnitTest]
    public async Task ReadOrFallbackAsync_WhenCancelled_ReturnsFallbackWithoutRecordingFailure()
    {
        using var activity = new Activity("edit.readback.cancel").Start();
        var logger = CreateEnabledLogger();

        var result = await CommittedEditReadback.ReadOrFallbackAsync<string>(
            () => Task.FromException<string>(new OperationCanceledException()),
            "fallback-value",
            logger);

        result.Should().Be("fallback-value");
        activity.GetTagItem("honua.edit.readback_failed").Should().BeNull();
        activity.Events.Should().BeEmpty();
        logger.DidNotReceiveWithAnyArgs().Log(default, default, default(object)!, default, default!);
    }

    private static ILogger CreateEnabledLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }
}
