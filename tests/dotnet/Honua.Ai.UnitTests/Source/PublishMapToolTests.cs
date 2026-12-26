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
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Honua.Ai.UnitTests;

public sealed class PublishMapToolTests
{
    [UnitTheory]
    [InlineData("""{"title":"Parcels","visibility":"Public"}""", "Publish hosted map \"Parcels\" with visibility \"public\".")]
    [InlineData("""{"title":"Parcels"}""", "Publish hosted map \"Parcels\" with visibility \"private\".")]
    public void DescribeProposal_NamesTheVisibility(string arguments, string expected)
    {
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);

        tool.DescribeProposal(JsonSerializer.Deserialize<JsonElement>(arguments)).Summary.Should().Be(expected);
    }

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
        result.StructuredContent!.Value.GetProperty("code").GetString().Should().Be(McpErrorMapper.Codes.Unavailable);
    }

    [UnitTest]
    public async Task InvokeAsync_DefaultPrivateVisibility_StoresConsoleActorIdForOwnerMatch()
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
        using var args = JsonDocument.Parse("""{"title": "Private Map", "routeSlug": "private-map"}""");

        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var publicationId = result.StructuredContent!.Value.GetProperty("publicationId").GetString()!;
        var detail = await service.GetAsync(publicationId);
        detail!.Versions.Should().ContainSingle().Which.CreatedBy.Should().Be("admin-user");
    }

    [UnitTest]
    public async Task InvokeAsync_MissingDependency_ThrowsPreconditionFailedException()
    {
        var service = Substitute.For<IContentPublicationService>();
        service.PublishAsync(
                Arg.Any<PublishContentRequest>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<ContentPublicationDetail>>(_ =>
                throw new ContentPublicationDependencyException("Published service 'missing-svc' was not found."));
        var context = CreateAdminHttpContext(service);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""
            {
              "title": "Dependent Map",
              "dependencies": [{ "kind": "published-service", "refId": "missing-svc" }]
            }
            """);

        var act = () => tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*missing-svc*");
    }

    [UnitTest]
    public async Task InvokeAsync_PublishedServiceRegistryUnavailable_MapsToUnavailableMcpError()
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
              "title": "Registry Dependent Map",
              "dependencies": [{ "kind": "published-service", "refId": "parcels-svc" }]
            }
            """);

        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.StructuredContent!.Value.GetProperty("code").GetString().Should().Be(McpErrorMapper.Codes.Unavailable);
        result.StructuredContent!.Value.GetProperty("retryable").GetBoolean().Should().BeFalse();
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

    [UnitTest]
    public async Task ProposeAndInvoke_TenantBoundAdminWithoutPlatformAuthority_ThrowsAuthorizationException()
    {
        var store = new InMemoryContentPublicationStore();
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider: null,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);
        var context = CreateTenantAdminHttpContext(service);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""{"title": "Tenant Map", "routeSlug": "tenant-map", "visibility": "public"}""");

        await FluentActions.Invoking(() => tool.ProposeAsync(context, args.RootElement, CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*Platform admin*");
        await FluentActions.Invoking(() => tool.InvokeAsync(context, args.RootElement, CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*Platform admin*");
    }

    [UnitTest]
    public async Task InvokeAsync_TenantBoundPlatformAdmin_PublishesSuccessfully()
    {
        var store = new InMemoryContentPublicationStore();
        var service = new ContentPublicationService(
            store,
            TimeProvider.System,
            graphProvider: null,
            publishedServiceStore: null,
            NullLogger<ContentPublicationService>.Instance);
        var context = CreatePlatformAdminHttpContext(service);
        var tool = new PublishMapTool(NullLogger<PublishMapTool>.Instance);
        using var args = JsonDocument.Parse("""{"title": "Platform Map", "routeSlug": "platform-map"}""");

        var result = await tool.InvokeAsync(context, args.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.StructuredContent!.Value.GetProperty("routeSlug").GetString().Should().Be("platform-map");
    }

    private static DefaultHttpContext CreateAdminHttpContext(IContentPublicationService? publicationService)
        => CreateHttpContext(publicationService, AuthorizationResult.Success());

    private static DefaultHttpContext CreateUnauthorizedHttpContext()
        => CreateHttpContext(publicationService: null, AuthorizationResult.Failed());

    private static DefaultHttpContext CreateTenantAdminHttpContext(IContentPublicationService publicationService)
        => CreateMultiTenantHttpContext(publicationService, [ClaimTypes.Role, "admin"]);

    private static DefaultHttpContext CreatePlatformAdminHttpContext(IContentPublicationService publicationService)
        => CreateMultiTenantHttpContext(publicationService, [ClaimTypes.Role, "admin", ClaimTypes.Role, "platform_admin"]);

    private static DefaultHttpContext CreateMultiTenantHttpContext(
        IContentPublicationService publicationService,
        string[] rolePairs)
    {
        var context = CreateHttpContext(
            publicationService,
            AuthorizationResult.Success(),
            tenantOptions: new TenantContextOptions { Enabled = true });
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "tenant-admin"),
            new("tid", "tenant-a"),
        };
        for (var i = 0; i < rolePairs.Length; i += 2)
        {
            claims.Add(new Claim(rolePairs[i], rolePairs[i + 1]));
        }

        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        return context;
    }

    private static DefaultHttpContext CreateHttpContext(
        IContentPublicationService? publicationService,
        AuthorizationResult authorizationResult,
        TenantContextOptions? tenantOptions = null)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "admin-user"),
            new Claim(ClaimTypes.Role, "admin")
        ], "TestAuth");

        return new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = BuildServices(publicationService, authorizationResult, tenantOptions),
            TraceIdentifier = "trace-publish-map"
        };
    }

    private static ServiceProvider BuildServices(
        IContentPublicationService? publicationService,
        AuthorizationResult authorizationResult,
        TenantContextOptions? tenantOptions)
    {
        var authService = Substitute.For<IAuthorizationService>();
        authService.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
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
        if (tenantOptions is not null)
        {
            services.AddSingleton(Options.Create(tenantOptions));
        }

        if (publicationService is not null)
        {
            services.AddSingleton(publicationService);
        }

        return services.BuildServiceProvider();
    }
}
