// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Ai.ComponentTests;

public sealed class PublishMapMcpComponentTests
{
    [UnitTest]
    public async Task InvokeAsync_ValidPrivateMap_PersistsConsoleActorOwnerAndVersion()
    {
        var store = new InMemoryContentPublicationStore();
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider: null,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);
        var context = CreateAuthorizedContext(service, "component-owner");
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""{"title": "Component Map", "routeSlug": "component-map"}""");

        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var route = await service.ResolveRouteAsync("component-map");
        route.Should().NotBeNull();
        var active = await service.GetVersionAsync(route!.PublicationId, route.ActiveVersionId);
        active!.CreatedBy.Should().Be("component-owner");
    }

    [UnitTest]
    public void ErrorResult_DependencyExceptions_MapToStructuredMcpCodes()
    {
        var missing = McpToolHelpers.ErrorResult(
            new ContentPublicationDependencyException("Published service 'missing' was not found."));
        missing.IsError.Should().BeTrue();
        missing.StructuredContent!.Value.GetProperty("code").GetString()
            .Should().Be(McpErrorMapper.Codes.FailedPrecondition);

        var unavailable = McpToolHelpers.ErrorResult(
            new ContentPublicationDependencyException("Published service registry unavailable.", StatusCodes.Status503ServiceUnavailable));
        unavailable.IsError.Should().BeTrue();
        unavailable.StructuredContent!.Value.GetProperty("code").GetString()
            .Should().Be(McpErrorMapper.Codes.Unavailable);
    }

    private static DefaultHttpContext CreateAuthorizedContext(
        IContentPublicationService publicationService,
        string actorId)
    {
        var authService = Substitute.For<IAuthorizationService>();
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        approvalEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());

        var services = new ServiceCollection();
        services.AddSingleton(authService);
        services.AddSingleton(new OperatorApprovalGate(
            Substitute.For<IOperatorAuthorizationEvaluator>(),
            approvalEvaluator,
            NullLogger<OperatorApprovalGate>.Instance));
        services.AddSingleton(publicationService);

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, actorId),
            new Claim(ClaimTypes.Role, "admin")
        ], "TestAuth");

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = services.BuildServiceProvider(),
            TraceIdentifier = "trace-component"
        };
    }
}
