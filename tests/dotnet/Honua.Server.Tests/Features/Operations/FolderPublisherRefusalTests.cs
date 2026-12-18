// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.OperationsToolset;

// A signed-in publisher who is not an administrator reaches the folder-proposal step; the
// service's role list, or missing update rights on it, must still refuse the proposal.
public sealed partial class FolderOperationIntegrationTests
{
    public enum PublisherServiceAccess
    {
        Excluded,
        ReadOnly,
    }

    private const string ServiceOwnerRole = "service-owner";
    private const string AffectedServiceRefusal = "The requester does not have access to every affected service.";

    // Deleted roles keep their name as a tombstone, so every test needs a fresh one.
    private readonly string _catalogPublisherRole = $"catalog-publisher-{Guid.NewGuid():N}";

    [IntegrationTheory]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    [InlineData("service.move", PublisherServiceAccess.Excluded)]
    [InlineData("folder.update", PublisherServiceAccess.Excluded)]
    [InlineData("service.move", PublisherServiceAccess.ReadOnly)]
    public async Task SubmitFolderOperation_PublisherOutsideServiceAccess_DoesNotAcceptProposal(
        string operationId, PublisherServiceAccess access)
    {
        var initial = await SnapshotAsync();
        await ApplyAsync("folder.create", new() { ["name"] = "Destination", ["If-Match"] = FolderCatalogPrecondition.Compute(initial.Graph) });
        var created = await SnapshotAsync();
        var folderId = created.Graph.Folders.Single().Metadata.Id;
        if (operationId == "folder.update")
            await ApplyAsync("service.move", new() { ["folderId"] = folderId, ["If-Match"] = FolderCatalogPrecondition.Compute(created.Graph) });

        var restricted = await RestrictServiceAsync(access == PublisherServiceAccess.ReadOnly
            ? new AccessPolicy { AllowedRoles = [_catalogPublisherRole, ServiceOwnerRole], AllowedWriteRoles = [ServiceOwnerRole] }
            : new AccessPolicy { AllowedRoles = [ServiceOwnerRole], AllowedWriteRoles = [ServiceOwnerRole] });
        var parameters = new Dictionary<string, string?> { ["If-Match"] = FolderCatalogPrecondition.Compute(restricted.Graph) };
        if (operationId == "service.move") parameters["folderId"] = folderId;
        else
        {
            parameters["id"] = folderId;
            parameters["title"] = "Changed display title";
        }

        var payload = FolderPayload(operationId, parameters);
        var activeBefore = (await _proposals.ListActiveAsync()).Select(proposal => proposal.ProposalId).ToHashSet();
        await WithCatalogPublisherAsync(payload, async context =>
        {
            var result = await CreateRequesterProposalAsync(context, ProposalRequest(context, payload));
            result.Outcome.Should().Be(OperationGatewayOutcome.Blocked, result.Message);
            result.Message.Should().Be(AffectedServiceRefusal);
            result.ProposalId.Should().BeNull();
        });
        (await _proposals.ListActiveAsync()).Select(proposal => proposal.ProposalId).Should().BeSubsetOf(activeBefore);
        (await SnapshotAsync()).Etag.Should().Be(restricted.Etag);
    }

    // The publisher holds the operator grant, so only the service's role list decides; with write access the proposal is accepted.
    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    public async Task SubmitFolderOperation_PublisherWithServiceWriteAccess_AcceptsProposal()
    {
        var initial = await SnapshotAsync();
        await ApplyAsync("folder.create", new() { ["name"] = "Destination", ["If-Match"] = FolderCatalogPrecondition.Compute(initial.Graph) });
        var created = await SnapshotAsync();
        var restricted = await RestrictServiceAsync(
            new AccessPolicy { AllowedRoles = [_catalogPublisherRole], AllowedWriteRoles = [_catalogPublisherRole] });
        var payload = FolderPayload("service.move", new()
        {
            ["folderId"] = created.Graph.Folders.Single().Metadata.Id,
            ["If-Match"] = FolderCatalogPrecondition.Compute(restricted.Graph)
        });
        await WithCatalogPublisherAsync(payload, async context =>
        {
            var result = await CreateRequesterProposalAsync(context, ProposalRequest(context, payload));
            result.ProposalId.Should().NotBeNull(result.Message);
        });
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    public async Task ServiceMove_PublisherSuppliedPlanCannotBorrowAdministratorAuthorization()
    {
        var initial = await SnapshotAsync();
        await ApplyAsync("folder.create", new() { ["name"] = "Destination", ["If-Match"] = FolderCatalogPrecondition.Compute(initial.Graph) });
        var before = await SnapshotAsync();
        var pending = await ProposeAsync("service.move", new()
        {
            ["folderId"] = before.Graph.Folders.Single().Metadata.Id,
            ["If-Match"] = FolderCatalogPrecondition.Compute(before.Graph)
        });
        var original = (await _proposals.GetAsync(pending))!;
        var restricted = await RestrictServiceAsync(
            new AccessPolicy { AllowedRoles = [ServiceOwnerRole], AllowedWriteRoles = [ServiceOwnerRole] });
        var payload = JsonSerializer.Deserialize(original.Plan.ExecutionPayload!,
            AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)!;
        payload.Parameters["If-Match"] = FolderCatalogPrecondition.Compute(restricted.Graph);
        await WithCatalogPublisherAsync(payload, async context =>
        {
            var result = await _fixture.Services.GetRequiredService<IOperationGateway>().CreateApprovalProposalAsync(original.Audit.OperationInstanceId!, new()
            {
                OperationId = "service.move",
                Kind = OperationClass.AdminConfigChange,
                RequestedBy = CanonicalSecurityActor.Resolve(context.User)!.ActorId,
                TenantId = original.TenantId,
                Plan = original.Plan with
                {
                    ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)
                }
            });
            result.Outcome.Should().Be(OperationGatewayOutcome.Blocked, result.Message);
            result.Message.Should().Be(AffectedServiceRefusal);
            result.ProposalId.Should().BeNull();
        });
        (await SnapshotAsync()).Etag.Should().Be(restricted.Etag);
    }

    private AdminApiOperationApprovalPayload FolderPayload(string operationId, Dictionary<string, string?> parameters) => new()
    {
        OperationId = operationId,
        ServiceName = "test",
        TenantId = "public",
        SchemaName = _fixture.CurrentSchema,
        Parameters = parameters
    };

    private static OperationGatewayRequest ProposalRequest(HttpContext context, AdminApiOperationApprovalPayload payload) => new()
    {
        OperationId = payload.OperationId,
        Kind = OperationClass.AdminConfigChange,
        TenantId = payload.TenantId,
        RequestedBy = CanonicalSecurityActor.Resolve(context.User)!.ActorId,
        IdempotencyKey = "folder-publisher-" + Guid.NewGuid().ToString("N"),
        Plan = new OperationProposalPlan
        {
            Summary = "Folder change by a catalog publisher",
            ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload)
        }
    };

    // The requester holds catalog publish rights through an operator role but is not an administrator.
    private async Task WithCatalogPublisherAsync(AdminApiOperationApprovalPayload payload, Func<HttpContext, Task> action)
    {
        using var scope = _fixture.Services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<IRoleStore>();
        var role = await roles.CreateRoleAsync(new RoleDefinition
        {
            Name = _catalogPublisherRole,
            Permissions =
            [
                new PermissionGrant
                {
                    Service = $"operator:{nameof(OperatorResourceType.Catalog)}",
                    Layer = "*",
                    Operation = nameof(OperatorOperation.Publish),
                },
                new PermissionGrant
                {
                    Service = $"operator:{nameof(OperatorResourceType.PublishedService)}",
                    Layer = "*",
                    Operation = nameof(OperatorOperation.Update),
                },
            ],
        });
        _memberships.Current = new PrincipalMembership(true, [_catalogPublisherRole]);
        try
        {
            await WithRequesterContextAsync(payload, context =>
            {
                context.User.IsInRole("admin").Should().BeFalse("the requester must not be an administrator");
                return action(context);
            }, "folder-requester");
        }
        finally
        {
            await roles.DeleteRoleAsync(role.RoleId);
        }
    }

    private async Task<MetadataV2GraphSnapshot> RestrictServiceAsync(AccessPolicy policy)
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
        var current = await store.GetCurrentAsync();
        return await store.SaveAsync(current.Graph with
        {
            Services = current.Graph.Services.Select(service => service.Metadata.Name == "test"
                ? service with { AccessPolicy = policy }
                : service).ToArray()
        }, current.Etag);
    }
}
