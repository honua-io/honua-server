// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpRequestCancellationTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "notifications/cancelled")]
    public async Task HandlePostAsync_CancelNotificationWhenRequestStoreFails_SucceedsSingleAndBatchAndLogs()
    {
        var store = new ConfigurableRequestStore(TimeProvider.System)
        {
            OnCancel = _ => throw new TimeoutException("cancel timed out")
        };
        var loggerProvider = new CapturingLoggerProvider();
        await using var services = BuildEndpointServices(store, loggerProvider);
        var manager = services.GetRequiredService<McpSessionManager>();
        var principalKey = McpAuthorizationHelper.ResolvePrincipalKey(McpTestFactory.AuthenticatedHttpContext().User);
        var session = (await manager.TryCreateSessionAsync(principalKey, false, null, CancellationToken.None))!;

        var singleContext = CreatePostContext(services, session,
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"r1"}}""");
        await McpEndpointExtensions.HandlePostAsync(singleContext, CancellationToken.None);
        singleContext.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);

        var batchContext = CreatePostContext(services, session,
            """[{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"r1"}},{"jsonrpc":"2.0","id":"p1","method":"ping"}]""");
        await McpEndpointExtensions.HandlePostAsync(batchContext, CancellationToken.None);
        batchContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        batchContext.Response.Body.Position = 0;
        using var batchDoc = await JsonDocument.ParseAsync(batchContext.Response.Body);
        batchDoc.RootElement.GetArrayLength().Should().Be(1);
        batchDoc.RootElement[0].GetProperty("id").GetString().Should().Be("p1");

        loggerProvider.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning
            && entry.EventId.Id == 8192
            && entry.Exception is TimeoutException);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "ping")]
    public async Task ProcessMessageAsync_AdmissionCapacityAndMissingAndOutage_ClassifiesAndLogsCorrectly()
    {
        var store = new ConfigurableRequestStore(TimeProvider.System);
        var loggerProvider = new CapturingLoggerProvider();
        await using var services = BuildEndpointServices(store, loggerProvider);
        var manager = services.GetRequiredService<McpSessionManager>();
        var surface = services.GetRequiredService<McpDataAccessSurface>();
        var principalKey = McpAuthorizationHelper.ResolvePrincipalKey(McpTestFactory.AuthenticatedHttpContext().User);
        var session = (await manager.TryCreateSessionAsync(principalKey, false, null, CancellationToken.None))!;

        store.OnRegister = _ => Task.FromResult(McpRequestState.Capacity);
        var capacityContext = CreatePostContext(services, session, """{"jsonrpc":"2.0","id":"cap","method":"ping"}""");
        using var capMsg = JsonDocument.Parse("""{"jsonrpc":"2.0","id":"cap","method":"ping"}""");
        var capacityResponse = await McpEndpointExtensions.ProcessMessageAsync(
            capacityContext, surface, capMsg.RootElement, principalKey, CancellationToken.None);

        capacityResponse!.Error.Should().NotBeNull();
        capacityResponse.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        capacityResponse.Error.Data.Retryable.Should().BeTrue();
        capacityResponse.Error.Data.RetryAfterSeconds.Should().BeGreaterThan(0);

        store.OnRegister = _ => Task.FromResult(McpRequestState.Missing);
        using var missMsg = JsonDocument.Parse("""{"jsonrpc":"2.0","id":"miss","method":"ping"}""");
        var missingResponse = await McpEndpointExtensions.ProcessMessageAsync(
            capacityContext, surface, missMsg.RootElement, principalKey, CancellationToken.None);

        missingResponse!.Error.Should().NotBeNull();
        missingResponse.Error!.Message.Should().ContainEquivalentOf("initialize");
        missingResponse.Error.Message.Should().NotContainEquivalentOf("admit another active request");

        var outage = new TimeoutException("register store timeout");
        store.OnRegister = _ => throw outage;
        using var errMsg = JsonDocument.Parse("""{"jsonrpc":"2.0","id":"err","method":"ping"}""");
        var outageResponse = await McpEndpointExtensions.ProcessMessageAsync(
            capacityContext, surface, errMsg.RootElement, principalKey, CancellationToken.None);

        outageResponse!.Error!.Data!.Code.Should().Be(McpErrorMapper.Codes.Unavailable);
        loggerProvider.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning
            && entry.EventId.Id == 8192
            && ReferenceEquals(entry.Exception, outage));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp")]
    [InterfaceOperation(TestProtocols.Mcp, "ping")]
    public async Task HandlePostAsync_BatchWithServerError_RecordsServedOutcomeError()
    {
        var store = new ConfigurableRequestStore(TimeProvider.System)
        {
            OnRegister = _ => throw new TimeoutException("batch register outage")
        };
        var loggerProvider = new CapturingLoggerProvider();
        await using var services = BuildEndpointServices(store, loggerProvider);
        var manager = services.GetRequiredService<McpSessionManager>();
        var principalKey = McpAuthorizationHelper.ResolvePrincipalKey(McpTestFactory.AuthenticatedHttpContext().User);
        var session = (await manager.TryCreateSessionAsync(principalKey, false, null, CancellationToken.None))!;

        var batchContext = CreatePostContext(services, session,
            """[{"jsonrpc":"2.0","id":"b1","method":"ping"}]""");
        await McpEndpointExtensions.HandlePostAsync(batchContext, CancellationToken.None);

        batchContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ServedOutcome.ResolveStatusCode(batchContext).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    private static ServiceProvider BuildEndpointServices(IMcpSessionStore store, CapturingLoggerProvider loggerProvider)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(loggerProvider));
        services.AddSingleton(store);
        services.AddSingleton(sp => new McpSessionManager(
            store: store,
            logger: sp.GetRequiredService<ILogger<McpSessionManager>>()));
        services.AddSingleton(new McpDataAccessSurface([], [], NullLogger<McpDataAccessSurface>.Instance));
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreatePostContext(IServiceProvider services, string sessionId, string body)
    {
        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services;
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/mcp";
        context.Request.ContentType = "application/json";
        context.Request.Headers[McpSessionManager.SessionHeaderName] = sessionId;
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class ConfigurableRequestStore(TimeProvider time) : IMcpSessionStore
    {
        private readonly McpSessionSharedStoreTests.FakeSharedSessionStore _inner = new(time);

        public Func<CancellationToken, Task<McpRequestState>>? OnRegister { get; set; }

        public Func<CancellationToken, Task<McpRequestState>>? OnCancel { get; set; }

        public Task SaveAsync(McpSessionRecord record, TimeSpan idleTimeout, CancellationToken cancellationToken)
            => _inner.SaveAsync(record, idleTimeout, cancellationToken);

        public Task<McpSessionRecord?> GetAsync(string sessionId, CancellationToken cancellationToken)
            => _inner.GetAsync(sessionId, cancellationToken);

        public Task<bool> TouchAsync(string sessionId, TimeSpan idleTimeout, CancellationToken cancellationToken)
            => _inner.TouchAsync(sessionId, idleTimeout, cancellationToken);

        public Task<bool> ExistsAsync(string sessionId, CancellationToken cancellationToken)
            => _inner.ExistsAsync(sessionId, cancellationToken);

        public Task RemoveAsync(string sessionId, CancellationToken cancellationToken)
            => _inner.RemoveAsync(sessionId, cancellationToken);

        public Task<bool> SetLogLevelAsync(string sessionId, string level, CancellationToken cancellationToken)
            => _inner.SetLogLevelAsync(sessionId, level, cancellationToken);

        public Task<McpPollResult> PollAsync(McpPollRequest request, CancellationToken cancellationToken)
            => _inner.PollAsync(request, cancellationToken);

        public Task<McpRequestState> UpdateRequestAsync(
            McpActiveRequest request, McpRequestOperation operation, CancellationToken cancellationToken)
        {
            if (operation == McpRequestOperation.Register && OnRegister is not null)
            {
                return OnRegister(cancellationToken);
            }

            if (operation == McpRequestOperation.Cancel && OnCancel is not null)
            {
                return OnCancel(cancellationToken);
            }

            return _inner.UpdateRequestAsync(request, operation, cancellationToken);
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, EventId EventId, Exception? Exception, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new SinkLogger(Entries);

        public void Dispose() { }

        private sealed class SinkLogger(List<(LogLevel, EventId, Exception?, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => entries.Add((logLevel, eventId, exception, formatter(state, exception)));
        }
    }
}
