// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpProtectedResourceMetadataTests
{
    [UnitTest]
    public void Startup_SignInConfiguredButNotListedForMcp_IsLoggedOnceAsInformation()
        => StartupMessages(CreateHttpContext(oidcEnabled: true, mcpProviders: []).RequestServices)
            .Should().ContainSingle().Which.Should()
            .StartWith("Information: ").And.Contain("Oidc:McpAuthorizationProviders").And.Contain("API key").And.Contain("only when it issues honua.mcp.* scopes");

    [UnitTest]
    public void Startup_WithoutSignIn_LogsNothing()
        => StartupMessages(CreateHttpContext(oidcEnabled: false, mcpProviders: []).RequestServices).Should().BeEmpty();

    [UnitTest]
    public void Startup_SignInListedForMcp_LogsNothing()
        => StartupMessages(CreateHttpContext(oidcEnabled: true).RequestServices).Should().BeEmpty();

    private static string[] StartupMessages(IServiceProvider configured)
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggers = Substitute.For<ILoggerFactory>();
        loggers.CreateLogger(Arg.Any<string>()).Returns(logger);
        var endpoints = Substitute.For<IEndpointRouteBuilder>();
        endpoints.DataSources.Returns([]);
        endpoints.ServiceProvider.Returns(new ServiceCollection()
            .AddSingleton(configured.GetRequiredService<IOptions<OidcAuthenticationOptions>>())
            .AddSingleton(loggers)
            .BuildServiceProvider());

        endpoints.MapMcpProtectedResourceMetadata();

        return logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => $"{call.GetArguments()[0]}: {call.GetArguments()[2]}")
            .ToArray();
    }
}
