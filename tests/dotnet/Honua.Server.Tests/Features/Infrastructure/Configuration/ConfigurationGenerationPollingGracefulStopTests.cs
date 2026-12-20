// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Configuration;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class ConfigurationGenerationPollingGracefulStopTests
{
    [UnitTest]
    public async Task ExecutePollOnceAsync_NonCancellationErrorDuringShutdown_LogsDebugAndDoesNotFault()
    {
        var logger = new RecordingLogger<ConfigurationGenerationPollingService>();
        using var poller = CreatePoller(logger);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => poller.ExecutePollOnceAsync(
            _ => Task.FromException<long>(new InvalidOperationException("database dropped")),
            cts.Token);

        await act.Should().NotThrowAsync();
        logger.Levels.Should().Equal(LogLevel.Debug);
    }

    [UnitTest]
    public async Task ExecutePollOnceAsync_NonCancellationErrorWhileRunning_LogsWarningOnce()
    {
        var logger = new RecordingLogger<ConfigurationGenerationPollingService>();
        using var poller = CreatePoller(logger);

        await poller.ExecutePollOnceAsync(
            _ => Task.FromException<long>(new InvalidOperationException("transient error")),
            CancellationToken.None);
        await poller.ExecutePollOnceAsync(
            _ => Task.FromException<long>(new InvalidOperationException("transient error")),
            CancellationToken.None);

        logger.Levels.Should().Equal(LogLevel.Warning);
    }

    [UnitTest]
    public async Task ExecutePollOnceAsync_OperationCanceledDuringShutdown_PropagatesForLoopExit()
    {
        var logger = new RecordingLogger<ConfigurationGenerationPollingService>();
        using var poller = CreatePoller(logger);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => poller.ExecutePollOnceAsync(
            token => Task.FromCanceled<long>(token),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Levels.Should().BeEmpty();
    }

    private static ConfigurationGenerationPollingService CreatePoller(
        ILogger<ConfigurationGenerationPollingService> logger)
        => new(
            new ServiceCollection().BuildServiceProvider(),
            Options.Create(new ConfigurationGenerationOptions()),
            logger);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Levels.Add(logLevel);
    }
}
