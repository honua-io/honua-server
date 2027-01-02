// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Core.Features.Configuration;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Configuration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Configuration;

[Collection("Security")]
[SecurityTest]
public sealed class EnvSecretReferenceSecretProviderTests
{
    private const string VariableName = "HONUA_TEST_SECRET_PROVIDER_ENV_VALUE";
    private const string VariableValue = "secret-provider-env-value-91c2";
    private const string MissingVariableName = "HONUA_TEST_SECRET_PROVIDER_ENV_MISSING";

    [UnitTest]
    public void ComposedSecretProvider_SupportsEnvProvider_AndRecognizesBothReferenceForms()
    {
        using var services = BuildServices(new CapturingLoggerProvider());
        var provider = services.GetRequiredService<ISecretProvider>();

        provider.GetSupportedProviders().Should().Contain("env");
        provider.IsSecretReference("env://" + VariableName).Should().BeTrue();
        provider.IsSecretReference("env:" + VariableName).Should().BeTrue();
        provider.IsSecretReference("plain-inline-value").Should().BeFalse();
        provider.IsSecretReference("unknown://" + VariableName).Should().BeFalse();
    }

    [UnitTest]
    public async Task ComposedSecretProvider_ResolvesEnvUriReference_WithoutLoggingTheValue()
    {
        var previous = Environment.GetEnvironmentVariable(VariableName);
        Environment.SetEnvironmentVariable(VariableName, VariableValue);
        try
        {
            var logs = new CapturingLoggerProvider();
            using var services = BuildServices(logs);
            var provider = services.GetRequiredService<ISecretProvider>();

            (await provider.GetSecretAsync("env://" + VariableName)).Should().Be(VariableValue);
            (await provider.CanResolveSecretAsync("env://" + VariableName)).Should().BeTrue();

            logs.Messages.Should().NotBeEmpty("secret access logging is enabled for this host");
            logs.Messages.Should().NotContain(message => message.Contains(VariableValue, StringComparison.Ordinal));
            logs.Messages.Should().Contain(message => message.Contains("env:***", StringComparison.Ordinal),
                "secret references are logged through the existing provider-prefix mask");
        }
        finally
        {
            Environment.SetEnvironmentVariable(VariableName, previous);
        }
    }

    [UnitTest]
    public async Task ComposedSecretProvider_MissingEnvVariable_FailsTypedAndDefaultsOnlyWhenAsked()
    {
        var previous = Environment.GetEnvironmentVariable(MissingVariableName);
        Environment.SetEnvironmentVariable(MissingVariableName, null);
        try
        {
            var logs = new CapturingLoggerProvider();
            using var services = BuildServices(logs);
            var provider = services.GetRequiredService<ISecretProvider>();

            await FluentActions.Awaiting(() => provider.GetSecretAsync("env://" + MissingVariableName))
                .Should().ThrowAsync<SecretNotFoundException>();
            (await provider.GetSecretOrDefaultAsync("env://" + MissingVariableName)).Should().BeNull();
            (await provider.CanResolveSecretAsync("env://" + MissingVariableName)).Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(MissingVariableName, previous);
        }
    }

    private static ServiceProvider BuildServices(CapturingLoggerProvider logs)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SecretProvider:LogSecretAccess"] = "true",
                ["SecretProvider:EnableCaching"] = "false",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder
            .SetMinimumLevel(LogLevel.Trace)
            .AddProvider(logs));
        ConfigurationServiceExtensions.AddSecretManagement(services, configuration);
        return services.BuildServiceProvider();
    }

    [UnitTheory]
    [InlineData("AzureKeyVault")]
    [InlineData("AzureManagedIdentityMetadata")]
    [InlineData("AwsSecretsManager")]
    [InlineData("AwsMetadata")]
    public void AddSecretManagement_SecretAndMetadataHttpClients_DisableRedirectsAndProxies(string clientName)
    {
        using var services = BuildServices(new CapturingLoggerProvider());
        var options = services
            .GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.Extensions.Http.HttpClientFactoryOptions>>()
            .Get(clientName);
        var builder = new StubHttpMessageHandlerBuilder();
        foreach (var configure in options.HttpMessageHandlerBuilderActions)
        {
            configure(builder);
        }

        var handler = builder.PrimaryHandler.Should().BeOfType<SocketsHttpHandler>().Subject;
        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseProxy.Should().BeFalse();
    }

    [UnitTest]
    public async Task SecretProvider_CachesHonorsTtlEvictsOldestAndSupportsFallback()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var resolver = Substitute.For<IConnectionSecretResolver>();
        resolver.GetSupportedProviders().Returns(["env", "azure", "aws"]);
        resolver.ResolveConnectionStringAsync("env:FIRST", Arg.Any<CancellationToken>())
            .Returns("v1", "v1-refreshed", "v1-after-evict");
        resolver.ResolveConnectionStringAsync("env:SECOND", Arg.Any<CancellationToken>()).Returns("v2");
        resolver.ResolveConnectionStringAsync("env:MISSING", Arg.Any<CancellationToken>())
            .Returns<string>(_ => throw new InvalidOperationException("missing"));
        resolver.CanResolveSecretAsync("env:FIRST", Arg.Any<CancellationToken>()).Returns(true);

        using var loggerFactory = LoggerFactory.Create(static _ => { });
        using var provider = new SecretProvider(
            resolver,
            Options.Create(new SecretProviderOptions { EnableCaching = true, CacheDuration = TimeSpan.FromMinutes(5), MaxCacheSize = 1 }),
            loggerFactory.CreateLogger<SecretProvider>(),
            clock);

        (await provider.GetSecretAsync("env:FIRST")).Should().Be("v1");
        (await provider.GetSecretAsync("env:FIRST")).Should().Be("v1");
        await resolver.Received(1).ResolveConnectionStringAsync("env:FIRST", Arg.Any<CancellationToken>());

        clock.Advance(TimeSpan.FromMinutes(6));
        (await provider.GetSecretAsync("env:FIRST")).Should().Be("v1-refreshed");
        (await provider.GetSecretAsync("env:SECOND")).Should().Be("v2");
        (await provider.GetSecretAsync("env:FIRST")).Should().Be("v1-after-evict");
        (await provider.GetSecretOrDefaultAsync("env:MISSING", "fallback")).Should().Be("fallback");
        (await provider.CanResolveSecretAsync("env:FIRST")).Should().BeTrue();
        (await provider.CanResolveSecretAsync("")).Should().BeFalse();
    }

    [UnitTest]
    public async Task SecretProvider_InternalOperationTimeout_LogsWrapsAndFallsBackWhileCallerCancelPropagates()
    {
        var logs = new CapturingLoggerProvider();
        var resolver = Substitute.For<IConnectionSecretResolver>();
        resolver.ResolveConnectionStringAsync("env:SLOW", Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), callInfo.Arg<CancellationToken>());
                return "never";
            });
        resolver.CanResolveSecretAsync("env:SLOW", Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), callInfo.Arg<CancellationToken>());
                return true;
            });

        using var loggerFactory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        using var provider = new SecretProvider(
            resolver,
            Options.Create(new SecretProviderOptions { EnableCaching = false, OperationTimeout = TimeSpan.FromMilliseconds(30) }),
            loggerFactory.CreateLogger<SecretProvider>());

        (await FluentActions.Awaiting(() => provider.GetSecretAsync("env:SLOW"))
            .Should().ThrowAsync<SecretNotFoundException>())
            .WithInnerException<TimeoutException>();
        (await provider.GetSecretOrDefaultAsync("env:SLOW", "default-after-timeout")).Should().Be("default-after-timeout");
        (await provider.CanResolveSecretAsync("env:SLOW")).Should().BeFalse();
        logs.Messages.Should().Contain(m => m.Contains("Failed to retrieve secret: env:***", StringComparison.Ordinal)
                                            && m.Contains("timed out", StringComparison.OrdinalIgnoreCase));

        using var callerCts = new CancellationTokenSource();
        await callerCts.CancelAsync();
        await FluentActions.Awaiting(() => provider.GetSecretAsync("env:SLOW", callerCts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class StubHttpMessageHandlerBuilder : Microsoft.Extensions.Http.HttpMessageHandlerBuilder
    {
        public override string? Name { get; set; }
        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();
        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];
        public override HttpMessageHandler Build() => PrimaryHandler;
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
                => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " | " + exception));
        }
    }
}
