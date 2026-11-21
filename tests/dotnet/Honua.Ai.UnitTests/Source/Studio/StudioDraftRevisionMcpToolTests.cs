// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Studio;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Studio;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed class StudioDraftRevisionMcpToolTests
{
    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();

    [UnitTest]
    public async Task RevisionTools_ListGetAndRestore_PaginateAndRestoreViaMutationRuntime()
    {
        var (httpContext, draftId, currentGeneration) = await SeedThreeGenerationsAsync();
        var listTool = new ListStudioDraftRevisionsTool(_jobService, NullLogger<ListStudioDraftRevisionsTool>.Instance);
        var page1 = await listTool.InvokeAsync(
            httpContext, McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","limit":1}"""), CancellationToken.None);
        page1.StructuredContent!.Value.GetProperty("currentGeneration").GetInt64().Should().Be(3);
        page1.StructuredContent.Value.GetProperty("revisions")[0].GetProperty("generation").GetInt64().Should().Be(2);
        page1.StructuredContent.Value.GetProperty("nextBeforeGeneration").GetInt64().Should().Be(2);

        var page2 = await listTool.InvokeAsync(
            httpContext, McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","limit":1,"beforeGeneration":2}"""), CancellationToken.None);
        page2.StructuredContent!.Value.GetProperty("revisions")[0].GetProperty("generation").GetInt64().Should().Be(1);
        page2.StructuredContent.Value.TryGetProperty("nextBeforeGeneration", out _).Should().BeFalse();

        var getTool = new GetStudioDraftRevisionTool(_jobService, NullLogger<GetStudioDraftRevisionTool>.Instance);
        var rev1 = await getTool.InvokeAsync(
            httpContext, McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","generation":1}"""), CancellationToken.None);
        rev1.StructuredContent!.Value.GetProperty("envelope").GetProperty("body")
            .GetProperty("layers")[0].GetProperty("id").GetString().Should().Be("layer-styled");

        var restoreTool = new RestoreStudioDraftRevisionTool(_jobService, NullLogger<RestoreStudioDraftRevisionTool>.Instance);
        var restored = await restoreTool.InvokeAsync(
            httpContext,
            McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","targetGeneration":1,"expectedGeneration":{{currentGeneration}}}"""),
            CancellationToken.None);
        var content = restored.StructuredContent!.Value;
        content.GetProperty("generation").GetInt64().Should().Be(4);
        content.GetProperty("operation").GetProperty("operationId").GetString().Should().Be("studio.draft.restore-revision");
        content.GetProperty("envelope").GetProperty("body")
            .GetProperty("layers")[0].GetProperty("id").GetString().Should().Be("layer-styled");
    }

    [UnitTest]
    public async Task RevisionTools_RefuseUnauthorizedOwnerOrTenantBeforeReadingOrRestoring()
    {
        var (httpContext, lifecycle, runtime, draftId) = CreateUnauthorizedContext();
        var listTool = new ListStudioDraftRevisionsTool(_jobService, NullLogger<ListStudioDraftRevisionsTool>.Instance);
        var getTool = new GetStudioDraftRevisionTool(_jobService, NullLogger<GetStudioDraftRevisionTool>.Instance);
        var restoreTool = new RestoreStudioDraftRevisionTool(_jobService, NullLogger<RestoreStudioDraftRevisionTool>.Instance);

        await FluentActions.Invoking(() => listTool.InvokeAsync(
                httpContext, McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}"}"""), CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .Where(ex => ex.PolicyCode == "studio_authorization/tenant_mismatch");
        await FluentActions.Invoking(() => getTool.InvokeAsync(
                httpContext, McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","generation":1}"""), CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .Where(ex => ex.PolicyCode == "studio_authorization/tenant_mismatch");
        await FluentActions.Invoking(() => restoreTool.InvokeAsync(
                httpContext, McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","targetGeneration":1,"expectedGeneration":2}"""), CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .Where(ex => ex.PolicyCode == "studio_authorization/tenant_mismatch");

        await lifecycle.DidNotReceiveWithAnyArgs().ListDraftRevisionsAsync(default!, default);
        await lifecycle.DidNotReceiveWithAnyArgs().GetDraftRevisionAsync(default, default, default);
        await runtime.DidNotReceiveWithAnyArgs().RestoreRevisionAsync(default!, default!, default);
    }

    [UnitTest]
    public async Task RestoreRevisionTool_RejectsStaleGenerationAndMissingRevisionWithoutWrites()
    {
        var (httpContext, lifecycle, draftId) = await SeedTwoGenerationsAsync();
        var restoreTool = new RestoreStudioDraftRevisionTool(_jobService, NullLogger<RestoreStudioDraftRevisionTool>.Instance);

        await FluentActions.Invoking(() => restoreTool.InvokeAsync(
                httpContext,
                McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","targetGeneration":1,"expectedGeneration":1}"""),
                CancellationToken.None))
            .Should().ThrowAsync<StudioDraftGenerationConflictException>()
            .Where(ex => ex.CurrentGeneration == 2);

        await FluentActions.Invoking(() => restoreTool.InvokeAsync(
                httpContext,
                McpTestFactory.ParseJson($$"""{"draftId":"{{draftId:D}}","targetGeneration":99,"expectedGeneration":2}"""),
                CancellationToken.None))
            .Should().ThrowAsync<GeoprocessingNotFoundException>();

        (await lifecycle.GetDraftAsync(draftId))!.Generation.Should().Be(2);
    }

    private static async Task<(HttpContext Context, Guid DraftId, long CurrentGeneration)> SeedThreeGenerationsAsync()
    {
        var (httpContext, lifecycle, draftId) = await SeedTwoGenerationsAsync();
        var third = (await lifecycle.UpdateDraftAsync(draftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = "undo-map",
            WorkspaceId = "ws-1",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Generation = 2,
            Envelope = BuildMapEnvelope(null),
        }))!;
        return (httpContext, draftId, third.Generation);
    }

    private static async Task<(HttpContext Context, IStudioPackageLifecycleService Lifecycle, Guid DraftId)> SeedTwoGenerationsAsync()
    {
        var services = new ServiceCollection();
        services.AddStudioPackageLifecycle();
        var provider = services.BuildServiceProvider();
        var lifecycle = provider.GetRequiredService<IStudioPackageLifecycleService>();
        var httpContext = McpTestFactory.AuthenticatedHttpContextWithServices(requestServices =>
        {
            requestServices.AddSingleton(lifecycle);
            requestServices.AddSingleton(provider.GetRequiredService<IStudioPackageValidator>());
            McpTestFactory.AddAllowingStudioAuthorization(requestServices);
        });
        var created = await lifecycle.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = "undo-map",
            WorkspaceId = "ws-1",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Envelope = BuildMapEnvelope("layer-styled"),
        });
        await lifecycle.UpdateDraftAsync(created.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = "undo-map",
            WorkspaceId = "ws-1",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Generation = 1,
            Envelope = BuildMapEnvelope("layer-intermediate"),
        });
        return (httpContext, lifecycle, created.DraftId);
    }

    private static (HttpContext Context, IStudioPackageLifecycleService Lifecycle, IStudioDraftMutationRuntime Runtime, Guid DraftId)
        CreateUnauthorizedContext()
    {
        var lifecycle = Substitute.For<IStudioPackageLifecycleService>();
        var runtime = Substitute.For<IStudioDraftMutationRuntime>();
        var authorization = Substitute.For<IStudioAuthorizationService>();
        var draftId = Guid.NewGuid();
        lifecycle.GetDraftAsync(draftId, Arg.Any<CancellationToken>()).Returns(new StudioPackageDraft
        {
            DraftId = draftId,
            ItemId = Guid.NewGuid(),
            PackageKey = "tenant-a-map",
            OwnerId = "owner-a",
            TenantId = "tenant-a",
            Family = StudioPackageFamily.Map,
            Envelope = BuildMapEnvelope("layer-1"),
            Validation = StudioValidationSummary.NotValidated,
            Generation = 2,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        authorization.ResolveCallerId(Arg.Any<ClaimsPrincipal>()).Returns("other-user");
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(), "other-user", Arg.Any<StudioAuthorizationOperation>(),
                "owner-a", "tenant-a", resourceId: draftId.ToString("D"), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(StudioAuthorizationDecision.Deny("studio_authorization/tenant_mismatch", "Cross-tenant denied."));

        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-b");
        var httpContext = McpTestFactory.AuthenticatedHttpContextWithServices(requestServices =>
        {
            requestServices.AddSingleton(lifecycle);
            requestServices.AddSingleton(runtime);
            requestServices.AddSingleton(authorization);
            requestServices.AddSingleton(tenantContext);
        });
        return (httpContext, lifecycle, runtime, draftId);
    }

    private static StudioPackageEnvelope BuildMapEnvelope(string? layerId) => new()
    {
        Family = StudioPackageFamily.Map,
        SchemaVersion = "1.0",
        Format = "honua-map-composition/v1",
        Body = JsonSerializer.SerializeToElement(new
        {
            layers = layerId is null ? Array.Empty<object>() : new object[] { new { id = layerId, sourceId = "src-1" } },
            sources = new[] { new { id = "src-1", bindingKey = "roads" } },
        }),
    };
}
