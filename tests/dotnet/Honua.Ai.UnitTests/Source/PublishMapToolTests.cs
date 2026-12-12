// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Honua.Ai.UnitTests;

public sealed class PublishMapToolTests
{
    [UnitTest]
    public void Describe_ExposesCanonicalSchemaAndWriteAnnotations()
    {
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        var descriptor = tool.Describe();

        descriptor.Name.Should().Be(PublishMapTool.ToolName);
        descriptor.InputSchema.GetProperty("properties").TryGetProperty("title", out _).Should().BeTrue();
        descriptor.OutputSchema.Should().NotBeNull();
        descriptor.Annotations!.ReadOnlyHint.Should().BeFalse();
        descriptor.Annotations.DestructiveHint.Should().BeFalse();
        tool.SideEffectClass.Should().Be(McpToolSideEffectClass.MutatesState);
    }

    [UnitTest]
    public async Task InvokeAsync_ValidMapRequest_PublishesThroughContentPublicationService()
    {
        var store = new InMemoryContentPublicationStore();
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider: null,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);
        var context = CreateAdminHttpContext(service);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""
            {
              "title": "Watershed Risk Map",
              "routeSlug": "watershed-risk",
              "visibility": "organization",
              "contentPayload": { "version": 8, "sources": {}, "layers": [] }
            }
            """);

        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var structured = result.StructuredContent!.Value;
        structured.GetProperty("status").GetString().Should().Be("published");
        structured.GetProperty("routeSlug").GetString().Should().Be("watershed-risk");
        structured.GetProperty("routePath").GetString().Should().Be("/api/v1/published/watershed-risk");
        structured.GetProperty("visibility").GetString().Should().Be("organization");
        structured.GetProperty("revision").GetInt64().Should().Be(1);
    }

    [UnitTest]
    public async Task InvokeAsync_MissingTitleAndSlug_ThrowsValidationException()
    {
        var service = Substitute.For<IContentPublicationService>();
        var context = CreateAdminHttpContext(service);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("{}");

        var act = () => tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*title*routeSlug*");
    }

    [UnitTest]
    public async Task InvokeAsync_DuplicateSlug_ThrowsPreconditionFailedException()
    {
        var store = new InMemoryContentPublicationStore();
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider: null,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);
        var context = CreateAdminHttpContext(service);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""{"title": "Flood Map", "routeSlug": "flood-map"}""");

        await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);
        var act = () => tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*flood-map*");
    }

    [UnitTest]
    public async Task InvokeAsync_ServiceUnavailable_ReturnsErrorResult()
    {
        var context = CreateAdminHttpContext(publicationService: null);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""{"title": "Flood Map"}""");

        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        result.IsError.Should().BeTrue();
    }

    [UnitTest]
    public async Task InvokeAsync_UnauthorizedCaller_ThrowsAuthorizationException()
    {
        var context = CreateUnauthorizedHttpContext();
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""{"title": "Flood Map"}""");

        var act = () => tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    private static DefaultHttpContext CreateAdminHttpContext(IContentPublicationService? publicationService)
        => CreateHttpContext(publicationService, AuthorizationResult.Success());

    private static DefaultHttpContext CreateUnauthorizedHttpContext()
        => CreateHttpContext(publicationService: null, AuthorizationResult.Failed());

    private static DefaultHttpContext CreateHttpContext(
        IContentPublicationService? publicationService,
        AuthorizationResult authorizationResult)
    {
        var authService = Substitute.For<IAuthorizationService>();
        authService.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object?>(),
                Arg.Any<string>())
            .Returns(authorizationResult);

        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        approvalEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());

        var services = new ServiceCollection();
        services.AddSingleton(authService);
        services.AddSingleton(new OperatorApprovalGate(
            Substitute.For<IOperatorAuthorizationEvaluator>(),
            approvalEvaluator,
            NullLogger<OperatorApprovalGate>.Instance));
        if (publicationService is not null)
        {
            services.AddSingleton(publicationService);
        }

        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "admin-user"),
            new Claim(ClaimTypes.Role, "admin")
        ], "TestAuth");

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = services.BuildServiceProvider(),
            TraceIdentifier = "trace-publish-map"
        };
    }
}
