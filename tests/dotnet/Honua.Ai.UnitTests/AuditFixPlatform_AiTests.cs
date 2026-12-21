// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Ai.UnitTests;

public sealed class AuditFixPlatform_AiTests
{
    [UnitTest]
    public async Task AI07_WorkspaceResource_DeniesCrossTenantAndFixesSingleTenantSharedWorkspace()
    {
        var roleStore = Substitute.For<IRoleStore>();
        roleStore.GetEffectivePermissionsAsync(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => new EffectivePermissions
            {
                UserId = call.ArgAt<string>(0),
                Roles = call.ArgAt<IReadOnlyList<string>>(1),
                Permissions = [new PermissionGrant { Service = "operator:workspace", Layer = "*", Operation = "read" }],
            });
        var evaluator = new OperatorAuthorizationEvaluator(
            new SingleServiceScopeFactory(typeof(IRoleStore), roleStore),
            Options.Create(new RbacOptions { WorkspaceScopeClaimType = "groups" }),
            NullLogger<OperatorAuthorizationEvaluator>.Instance);

        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.EnsureCallerAuthorizedAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorAuthorizationRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var decision = evaluator.EvaluateAsync(
                    call.Arg<ClaimsPrincipal>(),
                    call.Arg<OperatorAuthorizationRequest>(),
                    call.Arg<CancellationToken>()).GetAwaiter().GetResult();
                if (!decision.IsAllowed)
                {
                    throw new GeoprocessingAuthorizationException(
                        decision.RequiresAuthentication,
                        decision.FailureReason ?? "denied",
                        OperatorResourceType.Workspace,
                        OperatorOperation.Read);
                }

                return Task.CompletedTask;
            });

        // 1. Multi-tenant cross-tenant isolation: Bob in tenant-b (even with groups=tenant-a) must NOT read Alice's tenant-a workspace.
        var personalLifecycle = Substitute.For<IWorkspaceLifecycleService>();
        personalLifecycle.GetWorkspaceAsync("ws-personal", Arg.Any<CancellationToken>())
            .Returns(new Workspace
            {
                WorkspaceId = "ws-personal",
                Kind = WorkspaceKind.Scratch,
                Label = "alice-ws",
                OwnerId = "alice",
                ScopeId = "tenant-a",
                State = WorkspaceLifecycleState.Active,
                CreatedAt = DateTimeOffset.UnixEpoch,
            });
        var personalResource = new WorkspaceResource(
            jobService,
            new SingleServiceScopeFactory(typeof(IWorkspaceLifecycleService), personalLifecycle),
            NullLogger<WorkspaceResource>.Instance);

        var bobInTenantB = CreateHttpContext("bob", scope: "tenant-a", tenantId: "tenant-b");
        var crossTenantAct = () => personalResource.ReadAsync(bobInTenantB, "honua://workspaces/ws-personal", CancellationToken.None);
        await crossTenantAct.Should().ThrowAsync<GeoprocessingNotFoundException>();

        // 2. Single-tenant shared workspace: team member reads, non-member owner is denied.
        var sharedLifecycle = Substitute.For<IWorkspaceLifecycleService>();
        sharedLifecycle.GetWorkspaceAsync("ws-shared", Arg.Any<CancellationToken>())
            .Returns(new Workspace
            {
                WorkspaceId = "ws-shared",
                Kind = WorkspaceKind.Scratch,
                Label = "team-ws",
                OwnerId = "alice",
                ScopeId = "team-gis",
                State = WorkspaceLifecycleState.Active,
                CreatedAt = DateTimeOffset.UnixEpoch,
            });
        var sharedResource = new WorkspaceResource(
            jobService,
            new SingleServiceScopeFactory(typeof(IWorkspaceLifecycleService), sharedLifecycle),
            NullLogger<WorkspaceResource>.Instance);

        var teamMember = CreateHttpContext("carol", scope: "team-gis", tenantId: null);
        var allowed = await sharedResource.ReadAsync(teamMember, "honua://workspaces/ws-shared", CancellationToken.None);
        allowed.Contents.Should().ContainSingle();

        var nonMemberOwner = CreateHttpContext("alice", scope: null, tenantId: null);
        var ownerDeniedAct = () => sharedResource.ReadAsync(nonMemberOwner, "honua://workspaces/ws-shared", CancellationToken.None);
        await ownerDeniedAct.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    private static DefaultHttpContext CreateHttpContext(string userId, string? scope, string? tenantId)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, userId),
            new("roles", "operator"),
        };
        if (scope is not null)
        {
            claims.Add(new Claim("groups", scope));
        }

        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
        };
        if (tenantId is not null)
        {
            var tenant = new RequestTenantContext();
            tenant.Set(tenantId, TenantContextSource.Claim);
            context.RequestServices = new ServiceCollection()
                .AddSingleton<ITenantContext>(tenant)
                .BuildServiceProvider();
        }

        return context;
    }

    private sealed class SingleServiceScopeFactory(Type serviceType, object instance)
        : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(serviceType, instance);

        private sealed class Scope(Type serviceType, object instance) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type requestedType) => requestedType == serviceType ? instance : null;

            public void Dispose()
            {
            }
        }
    }
}
