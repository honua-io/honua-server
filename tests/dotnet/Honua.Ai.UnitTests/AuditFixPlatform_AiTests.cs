// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Ai.Grounding;
using Honua.Ai.Grounding.Spec;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Tests.Features.Grounding.Spec;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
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

    [UnitTest]
    public async Task NLQ03_SpecGroundingService_SummaryScopeRejectsUnknownHiddenColumnsAndInvalidCql2()
    {
        var parcels = SpecGroundingTestSupport.CreateLayer(
            1,
            "Parcels",
            description: null,
            new MetadataV2Field { Name = "zoning", Type = MetadataV2FieldType.String });
        using var harness = new SpecGroundingHarness(parcels);

        var specWithParcels = (await harness.Service.MutateAsync(
            SpecGroundingTestSupport.CreateEmptySpecDocument(),
            "use Parcels",
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None)).Mutation!.NextSpec;
        var sourceId = specWithParcels.Sources[0].Id;

        // Hidden / unknown column must be rejected as InvalidMutation.
        var hiddenColumnResult = await harness.Service.MutateAsync(
            specWithParcels,
            $"filters {sourceId} where secret_ssn = '000' OR 1=1",
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None);
        hiddenColumnResult.ErrorKind.Should().Be(
            SpecGroundingErrorKind.InvalidMutation,
            $"unexpected error message: '{hiddenColumnResult.ErrorMessage}'");

        // Invalid CQL2 syntax must be rejected as InvalidMutation.
        var syntaxErrorResult = await harness.Service.MutateAsync(
            specWithParcels,
            $"filters {sourceId} where zoning ===",
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None);
        syntaxErrorResult.ErrorKind.Should().Be(SpecGroundingErrorKind.InvalidMutation);

        // Valid visible column succeeds.
        var validResult = await harness.Service.MutateAsync(
            specWithParcels,
            $"filters {sourceId} where zoning = 'R1'",
            context: null,
            clarificationAnswer: null,
            principal: null,
            CancellationToken.None);
        validResult.ErrorKind.Should().BeNull();
        validResult.Mutation.Should().NotBeNull();
    }

    [UnitTest]
    public async Task NLQ04_SpecGroundingEndpoint_EnforcesLicenseGateBeforeParsingSpec()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Community))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        // Invalid spec payload that would return 400 Bad Request if ReadSpecDocument ran before LicenseGate.
        var body = """{"turn":"use parcels as parcels","spec":{"invalid":true}}""";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        httpContext.Request.ContentType = "application/json";

        using var harness = new SpecGroundingHarness();
        var handleMutate = typeof(SpecGroundingEndpointExtensions).GetMethod(
            "HandleMutateAsync",
            BindingFlags.Static | BindingFlags.NonPublic);
        handleMutate.Should().NotBeNull();

        var result = await (Task<IResult>)handleMutate!.Invoke(null, [httpContext, harness.Service, CancellationToken.None])!;
        var statusCodeResult = result as IStatusCodeHttpResult;
        statusCodeResult.Should().NotBeNull();
        statusCodeResult!.StatusCode.Should().Be(StatusCodes.Status402PaymentRequired);
    }

    [UnitTest]
    public async Task NLQ05_SpecGroundingService_HeavyConfirmationIntentIdCannotReplayAcrossUnrelatedSpecs()
    {
        var layerA = SpecGroundingTestSupport.CreateLayer(1, "Parcels A");
        var layerB = SpecGroundingTestSupport.CreateLayer(2, "Parcels B");
        using var harness = new SpecGroundingHarness(layerA, layerB);

        var specA = (await harness.Service.MutateAsync(
            SpecGroundingTestSupport.CreateEmptySpecDocument(),
            "use Parcels A",
            null, null, null, CancellationToken.None)).Mutation!.NextSpec;

        var specB = (await harness.Service.MutateAsync(
            SpecGroundingTestSupport.CreateEmptySpecDocument(),
            "use Parcels B",
            null, null, null, CancellationToken.None)).Mutation!.NextSpec;

        var turnA = $"runs zonal_stats as stats on input=@{specA.Sources[0].Id}";
        var turnB = $"runs zonal_stats as stats on input=@{specB.Sources[0].Id}";
        var turn1A = await harness.Service.MutateAsync(specA, turnA, null, null, null, CancellationToken.None);
        turn1A.Clarification.Should().NotBeNull();
        var intentIdA = turn1A.Clarification!.Request.IntentId;

        var answerFromA = new ClarificationResponse
        {
            IntentId = intentIdA,
            Answers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["heavy.confirm"] = ["true"],
            },
        };

        // Replaying spec A's heavy confirmation IntentId against unrelated spec B must still require confirmation.
        var replayedOnSpecB = await harness.Service.MutateAsync(specB, turnB, null, answerFromA, null, CancellationToken.None);
        replayedOnSpecB.Clarification.Should().NotBeNull("heavy confirmation IntentId from spec A must not replay on unrelated spec B");
        replayedOnSpecB.Clarification!.Request.IntentId.Should().NotBe(intentIdA);

        // Confirming on the original spec A with its own IntentId clears the heavy confirmation gate.
        var confirmedOnSpecA = await harness.Service.MutateAsync(specA, turnA, null, answerFromA, null, CancellationToken.None);
        confirmedOnSpecA.Clarification.Should().BeNull();
    }

    [UnitTest]
    public void NLQ06_MetadataV2SpecCatalogSnapshot_HandlesDuplicateStorageLayerIdsWithoutThrowing()
    {
        var layers = new[]
        {
            new GroundingCatalogLayer(1, "Parcels Public", null, 4326, []),
            new GroundingCatalogLayer(1, "Parcels Internal View", null, 4326, []),
        };

        var act = () => new MetadataV2SpecCatalogSnapshot(layers);
        act.Should().NotThrow();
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
