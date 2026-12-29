// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Trait("Tier", "Fast")]
public sealed class ProposalEndpointsEndedListTests
{
    private const string DefaultRequester = "agent:ops";

    [Theory]
    [InlineData("failed", OperationProposalStatus.Failed)]
    [InlineData("rejected", OperationProposalStatus.Rejected)]
    [InlineData("succeeded", OperationProposalStatus.Succeeded)]
    [InlineData("rolledBack", OperationProposalStatus.RolledBack)]
    [InlineData("cancelled", OperationProposalStatus.Cancelled)]
    [InlineData("expired", OperationProposalStatus.Expired)]
    public async Task ListProposals_WithEndedStatus_ReturnsEndedProposalsFromStore(
        string statusQuery,
        OperationProposalStatus expectedStatus)
    {
        var store = Substitute.For<IOperationProposalStore>();
        EndedProposalQuery? capturedQuery = null;
        store.ListEndedAsync(Arg.Do<EndedProposalQuery>(query => capturedQuery = query), Arg.Any<CancellationToken>())
            .Returns([CreateProposal("proposal-ended-1", expectedStatus, "tenant-a")]);

        using var services = CreateServices("tenant-a", store);
        var result = await InvokeListAsync(
            CreateContext(services, "admin"),
            store,
            new ListQuery(statusQuery, nameof(OperationClass.AdminConfigChange), " agent:ops "));

        var response = (ProposalListResponse)((IValueHttpResult)result).Value!;
        response.Proposals.Should().ContainSingle(item =>
            item.ProposalId == "proposal-ended-1" && item.Status == expectedStatus.ToString());
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Status.Should().Be(expectedStatus);
        capturedQuery.Kind.Should().Be(OperationClass.AdminConfigChange);
        capturedQuery.RequestedBy.Should().Be(DefaultRequester);
        capturedQuery.Owner.Should().Be(new ProposalOwnerScope("tenant-a") { IncludesUnowned = false });
        await store.DidNotReceiveWithAnyArgs().ListActiveAsync(default, default);
    }

    [Fact]
    public async Task ListProposals_WithoutStatus_UsesActiveStoreAndExcludesEndedProposals()
    {
        var store = Substitute.For<IOperationProposalStore>();
        store.ListActiveAsync(Arg.Any<OperationClass?>(), Arg.Any<CancellationToken>())
            .Returns([
                CreateProposal("proposal-open", OperationProposalStatus.AwaitingApproval, "tenant-a"),
                CreateProposal("proposal-failed", OperationProposalStatus.Failed, "tenant-a"),
            ]);

        using var services = CreateServices("tenant-a", store);
        var result = await InvokeListAsync(CreateContext(services, "admin"), store, new ListQuery(null, null, null));

        var response = (ProposalListResponse)((IValueHttpResult)result).Value!;
        response.Proposals.Should().ContainSingle(item => item.ProposalId == "proposal-open");
        await store.DidNotReceiveWithAnyArgs().ListEndedAsync(default!, default);
    }

    [Theory]
    [InlineData("tenant-a", 1)]
    [InlineData("tenant-b", 0)]
    public async Task ListProposals_WithEndedStatus_FiltersByCallerTenant(string callerTenant, int expectedCount)
    {
        var store = Substitute.For<IOperationProposalStore>();
        EndedProposalQuery? capturedQuery = null;
        store.ListEndedAsync(Arg.Do<EndedProposalQuery>(query => capturedQuery = query), Arg.Any<CancellationToken>())
            .Returns([CreateProposal("proposal-ended-a", OperationProposalStatus.Failed, "tenant-a")]);

        using var services = CreateServices(callerTenant, store);
        var result = await InvokeListAsync(CreateContext(services, "admin"), store, new ListQuery("failed", null, null));

        var response = (ProposalListResponse)((IValueHttpResult)result).Value!;
        response.Proposals.Should().HaveCount(expectedCount);
        capturedQuery!.Owner.Should().Be(new ProposalOwnerScope(callerTenant) { IncludesUnowned = false });
    }

    [Fact]
    public async Task ListProposals_WithEndedStatus_PlatformAdminListsAcrossTenants()
    {
        var store = Substitute.For<IOperationProposalStore>();
        EndedProposalQuery? capturedQuery = null;
        store.ListEndedAsync(Arg.Do<EndedProposalQuery>(query => capturedQuery = query), Arg.Any<CancellationToken>())
            .Returns([CreateProposal("proposal-ended-a", OperationProposalStatus.Failed, "tenant-a")]);

        using var services = CreateServices("tenant-b", store);
        var result = await InvokeListAsync(CreateContext(services, "platform_admin"), store, new ListQuery("failed", null, null));

        var response = (ProposalListResponse)((IValueHttpResult)result).Value!;
        response.Proposals.Should().ContainSingle(item => item.ProposalId == "proposal-ended-a");
        capturedQuery!.Owner.Should().BeNull();
    }

    private sealed record ListQuery(string? Status, string? Kind, string? RequestedBy);

    private static async Task<IResult> InvokeListAsync(
        HttpContext context,
        IOperationProposalStore store,
        ListQuery query)
    {
        var method = typeof(ProposalEndpoints).GetMethod(
            "HandleListProposals",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        return await (Task<IResult>)method.Invoke(
            null,
            [query.Status, query.Kind, query.RequestedBy, context, store, tenantContext])!;
    }

    private static ServiceProvider CreateServices(string tenantId, IOperationProposalStore store)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        tenant.Source.Returns(TenantContextSource.Claim);
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(tenant)
            .AddSingleton(store)
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true, DefaultTenantId = "public" }))
            .BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services, string role)
        => new()
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test")),
        };

    private static OperationProposal CreateProposal(
        string id,
        OperationProposalStatus status,
        string tenantId)
        => new()
        {
            ProposalId = id,
            TenantId = tenantId,
            Kind = OperationClass.AdminConfigChange,
            Status = status,
            RequestedBy = DefaultRequester,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ApprovalExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            Plan = new OperationProposalPlan { Summary = $"Proposal {id}" },
            ResolutionReason = status == OperationProposalStatus.Failed ? "Admin API returned 409 (Conflict)." : null,
        };
}
