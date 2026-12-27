// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Alerts.Ops;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class ProposalReaderRedactionTests
{
    private const string Secret = "secret-proposal-token-98765";
    private const string ProposalId = "proposal-redacted";

    [UnitTest]
    public void OpsReminderNotices_ForProposal_RedactsCredentialsInSummary()
    {
        var proposal = CredentialProposal("admin-owner");
        var schedule = new OpsNotificationSchedule
        {
            Source = "proposal",
            SubjectId = ProposalId,
            EpisodeId = Guid.NewGuid(),
            FirstSeenAt = DateTimeOffset.UtcNow,
            Severity = OpsFindingSeverity.Warning,
            NoticeNumber = 0,
            Revision = 1,
        };

        var notification = OpsReminderNotices.ForProposal(schedule, proposal);

        notification.Body.Should().NotContain(Secret).And.Contain("[REDACTED]");
    }

    [UnitTest]
    public async Task McpOperatorReadService_ListProposalsAsync_RedactsCredentialsInSummary()
    {
        var proposal = CredentialProposal("admin-owner");
        var store = Substitute.For<IOperationProposalStore>();
        store.ListActiveAsync(Arg.Any<OperationClass?>(), Arg.Any<CancellationToken>()).Returns([proposal]);
        await using var provider = BuildProvider(store);
        var auth = Substitute.For<IAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        var service = new McpOperatorReadService(auth, provider);

        var result = await service.ListProposalsAsync(AdminPrincipal("admin-owner"), new McpListProposalsArgument(), default);

        var summary = result.GetProperty("proposals")[0].GetProperty("summary").GetString();
        summary.Should().NotContain(Secret).And.Contain("[REDACTED]");
    }

    [UnitTest]
    public async Task ProposalStatusResource_ReadAsync_RedactsCredentialsAcrossAllPlanFields()
    {
        var principal = AdminPrincipal("admin-owner");
        var actorId = CanonicalSecurityActor.Resolve(principal)!.ActorId;
        var proposal = CredentialProposal(actorId);
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        await using var provider = BuildProvider(store);
        var context = new DefaultHttpContext { User = principal, RequestServices = provider };
        var resource = new ProposalStatusResource(NullLogger<ProposalStatusResource>.Instance);

        var read = await resource.ReadAsync(context, $"honua://proposals/{ProposalId}", default);

        var text = read.Contents.Single().Text!;
        text.Should().NotContain(Secret).And.Contain("[REDACTED]");
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("summary").GetString().Should().Contain("[REDACTED]");
        json.RootElement.GetProperty("diff")[0].GetString().Should().Contain("[REDACTED]");
        json.RootElement.GetProperty("dryRun")[0].GetString().Should().Contain("[REDACTED]");
        json.RootElement.GetProperty("warnings")[0].GetString().Should().Contain("[REDACTED]");
        json.RootElement.GetProperty("blockingReasons")[0].GetString().Should().Contain("[REDACTED]");
        json.RootElement.GetProperty("executionPayload").GetString().Should().Contain("[REDACTED]");
    }

    [UnitTest]
    public async Task ProposalStatusResource_ReadAsync_NonProposerImport_DescribesInlineDataAndRedactsCredentialsInDiff()
    {
        var reader = NonAdminReaderPrincipal("reviewer-1");
        var proposal = ImportToolCallProposal("other-agent-proposer");
        var store = Substitute.For<IOperationProposalStore>();
        store.GetAsync(ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        var auth = Substitute.For<IAuthorizationService>();
        auth.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        await using var provider = BuildProvider(store, auth);
        var context = new DefaultHttpContext { User = reader, RequestServices = provider };
        var resource = new ProposalStatusResource(NullLogger<ProposalStatusResource>.Instance);

        var read = await resource.ReadAsync(context, $"honua://proposals/{ProposalId}", default);

        var text = read.Contents.Single().Text!;
        text.Should().Contain("sha256")
            .And.Contain("a full administrator can open the content")
            .And.Contain("[REDACTED]")
            .And.NotContain("first-row-value")
            .And.NotContain(Secret);
        using var json = JsonDocument.Parse(text);
        json.RootElement.TryGetProperty("executionPayload", out _).Should().BeFalse();
        json.RootElement.GetProperty("diff")[1].GetString().Should()
            .Contain("sha256")
            .And.Contain("a full administrator can open the content")
            .And.Contain("[REDACTED]");
    }

    private static ServiceProvider BuildProvider(IOperationProposalStore store, IAuthorizationService? auth = null)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("public");
        var services = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton(tenant)
            .AddSingleton(Options.Create(new TenantContextOptions()))
            .AddSingleton<IProposalReviewView, ProposalContentReviewView>()
            .AddSingleton(Substitute.For<IGeoprocessingJobService>());
        if (auth is not null)
        {
            services.AddSingleton(auth);
        }

        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal NonAdminReaderPrincipal(string name)
        => new(new ClaimsIdentity(
            [
                new Claim("api_key_id", Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.NameIdentifier, name),
                new Claim(AdminApiKeyPermission.PermissionClaimType, "admin:read"),
            ],
            AuthenticationExtensions.ApiKeyScheme));

    private static OperationProposal ImportToolCallProposal(string requestedBy)
    {
        var args = $$$"""{"format":"csv","data":"id,name\n1,first-row-value","datasetName":"inspections","apiKey":"{{{Secret}}}"}""";
        var payload = JsonSerializer.Serialize(new { toolName = "honua_ingest_dataset", arguments = args });
        return new OperationProposal
        {
            ProposalId = ProposalId,
            TenantId = "public",
            OperationId = McpApprovedToolCall.OperationId,
            Kind = OperationClass.DataImport,
            Status = OperationProposalStatus.AwaitingApproval,
            RequestedBy = requestedBy,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Plan = new OperationProposalPlan
            {
                Summary = "Import 1 row into dataset 'inspections'.",
                Diff = ["tool: honua_ingest_dataset", ProposalInlineData.ArgumentsLine(args)],
                ExecutionPayload = payload,
            },
        };
    }

    private static ClaimsPrincipal AdminPrincipal(string name)
        => new(new ClaimsIdentity(
            [new Claim("api_key_id", Guid.NewGuid().ToString()), new Claim(ClaimTypes.NameIdentifier, name), new Claim(ClaimTypes.Role, "admin")],
            AuthenticationExtensions.ApiKeyScheme));

    private static OperationProposal CredentialProposal(string requestedBy) => new()
    {
        ProposalId = ProposalId,
        TenantId = "public",
        OperationId = "admin.service.update",
        Kind = OperationClass.AdminConfigChange,
        Status = OperationProposalStatus.AwaitingApproval,
        RequestedBy = requestedBy,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Plan = new OperationProposalPlan
        {
            Summary = $"Configure endpoint https://example.test/tiles?token={Secret}",
            Diff = [$"url: https://example.test/tiles?token={Secret}"],
            DryRun = [$"probe: https://example.test/tiles?token={Secret}"],
            Warnings = [$"header token={Secret}"],
            BlockingReasons = [$"invalid token={Secret}"],
            ExecutionPayload = $$$"""{"parameters":{"token":"{{{Secret}}}","visibility":"private"}}""",
        },
    };
}
